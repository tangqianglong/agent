using System.Collections.Concurrent;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed partial class RetainedGitReferenceReaperProductionTests
{
    [Theory]
    [InlineData("none", false)]
    [InlineData("ordinary", false)]
    [InlineData("cancellation", false)]
    [InlineData("none", true)]
    [InlineData("ordinary", true)]
    [InlineData("cancellation", true)]
    public async Task DiagnosticLog_ApprovalDriftStillAwaitsAuthoritativeManualRecovery(string fault, bool conflict)
    {
        var definition = CreateDefinition("agent/log-drift", Now.AddMinutes(-1), Guid.NewGuid());
        var store = new ScenarioStore(CreateSnapshot(definition)) { TerminalTransitionConflict = conflict };
        var jobs = new MultiJobStore([]);
        var git = new ScenarioGitTool(GitMode.Found, definition.ExpectedObjectId);
        using var services = CreateServices(git);
        var logger = new DiagnosticProbeLogger(fault);
        using var reaper = CreateDiagnosticReaper(store, jobs, services, logger);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(1, 0, 0, 0, conflict ? 0 : 1, conflict ? 1 : 0, 0), result);
        Assert.Equal(1, store.ManualRecoveryCalls);
        Assert.Equal(0, store.ScheduleRetryCalls);
        Assert.Equal(0, store.CompleteCalls);
        Assert.Equal(0, git.InspectCalls);
        Assert.Equal(0, git.DeleteCalls);
        Assert.Equal(conflict ? RetainedGitReferenceStatus.DeletionDispatched : RetainedGitReferenceStatus.ManualRecovery, store.Current.Status);
        Assert.Equal(conflict ? 1 : 2, store.Current.Revision);
        Assert.Equal(conflict ? null : "approval-identity-drift", store.Current.LastFailureCode);
        var log = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.IsType<RetainedGitReferenceIntegrityException>(log.Exception);
        Assert.Equal("Retained Git reference {RetentionId} drifted from its durable Job approval identity", log.Template);
        Assert.Equal(definition.RetentionId, log.Values["RetentionId"]);
    }

    [Theory]
    [InlineData("none", "retry")]
    [InlineData("ordinary", "retry")]
    [InlineData("cancellation", "retry")]
    [InlineData("none", "quarantine")]
    [InlineData("ordinary", "quarantine")]
    [InlineData("cancellation", "quarantine")]
    [InlineData("none", "conflict")]
    [InlineData("ordinary", "conflict")]
    [InlineData("cancellation", "conflict")]
    public async Task DiagnosticLog_ReconciliationFailurePreservesRetryBudgetAndCas(string fault, string disposition)
    {
        var definition = CreateDefinition("agent/log-retry", Now.AddMinutes(-1), Guid.NewGuid());
        var inner = new ScenarioStore(CreateSnapshot(definition));
        var store = new DiagnosticProbeStore(inner) { RetryConflict = disposition == "conflict" };
        var original = new InvalidOperationException("job-read-unavailable");
        var jobs = new DiagnosticFailureJobStore(original);
        var git = new ScenarioGitTool(GitMode.Found, definition.ExpectedObjectId);
        using var services = CreateServices(git);
        var logger = new DiagnosticProbeLogger(fault);
        var options = DiagnosticOptions();
        options.MaxAttempts = disposition == "quarantine" ? 1 : 20;
        using var reaper = CreateDiagnosticReaper(store, jobs, services, logger, options);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(1, 0, 0, disposition == "retry" ? 1 : 0,
            disposition == "quarantine" ? 1 : 0, disposition == "conflict" ? 1 : 0, 0), result);
        Assert.Equal(disposition == "quarantine" ? 1 : 0, store.ManualCalls);
        Assert.Equal(disposition == "quarantine" ? 0 : 1, store.RetryCalls);
        Assert.Equal(disposition == "quarantine" ? RetainedGitReferenceStatus.ManualRecovery : RetainedGitReferenceStatus.DeletionDispatched, inner.Current.Status);
        Assert.Equal(disposition == "conflict" ? 1 : 2, inner.Current.Revision);
        Assert.Equal(disposition switch { "retry" => "reconciliation-failed", "quarantine" => "attempts-exhausted", _ => null }, inner.Current.LastFailureCode);
        if (disposition == "retry") Assert.Equal(Now.AddSeconds(options.RetryBaseDelaySeconds), inner.Current.NextAttemptAt);
        Assert.Equal(0, git.InspectCalls);
        Assert.Equal(0, git.DeleteCalls);
        var log = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.Same(original, log.Exception);
        Assert.Equal("Retained Git reference {RetentionId} reconciliation failed and will be retried", log.Template);
        Assert.Equal(definition.RetentionId, log.Values["RetentionId"]);
    }

    [Theory]
    [InlineData("none", false)]
    [InlineData("ordinary", false)]
    [InlineData("none", true)]
    [InlineData("ordinary", true)]
    public async Task DiagnosticLog_RecoveryWriteMustSettleAndItsFailureMustPropagate(string fault, bool manual)
    {
        var definition = CreateDefinition("agent/log-write", Now.AddMinutes(-1), Guid.NewGuid());
        var inner = new ScenarioStore(CreateSnapshot(definition));
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new DiagnosticProbeStore(inner) { WriteCompletion = completion };
        IAgentJobStore jobs = manual ? new MultiJobStore([]) : new DiagnosticFailureJobStore(new InvalidOperationException("read-failed"));
        using var services = CreateServices(new MissingGitTool());
        using var reaper = CreateDiagnosticReaper(store, jobs, services, new DiagnosticProbeLogger(fault));
        var sweep = reaper.SweepAsync(CancellationToken.None);
        var failure = new IOException("durable-write-failed");
        try
        {
            Assert.True(store.WriteEntered.Task.IsCompletedSuccessfully);
            Assert.False(sweep.IsCompleted);
            completion.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => sweep));
            Assert.Equal(manual ? 1 : 0, store.ManualCalls);
            Assert.Equal(manual ? 0 : 1, store.RetryCalls);
            Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, inner.Current.Status);
            Assert.Null(inner.Current.LastFailureCode);
        }
        finally
        {
            completion.TrySetResult(false);
            // Observe every started task even on a regression assertion failure.
            try { await sweep.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("ordinary")]
    [InlineData("cancellation")]
    public async Task DiagnosticLog_CorruptClaimCannotStarveTheNextValidCandidate(string fault)
    {
        using var fixture = CreateReceiptFixture("whole-definition", candidateCount: 2);
        var logger = new DiagnosticProbeLogger(fault);
        var options = DiagnosticOptions();
        options.BatchSize = 2;
        using var reaper = CreateDiagnosticReaper(fixture.Store, fixture.Jobs, fixture.Services, logger, options);

        var result = await reaper.SweepAsync(CancellationToken.None);

        Assert.Equal(new RetainedGitReferenceSweepResult(2, 1, 0, 0, 0, 0, 1), result);
        Assert.Equal(2, fixture.Store.ClaimCalls);
        Assert.Equal(1, fixture.Jobs.LoadCalls);
        Assert.Equal(1, fixture.Locks.AcquireCalls);
        Assert.Equal(1, fixture.Git.DeleteCalls);
        var transition = Assert.Single(fixture.Store.Transitions);
        Assert.Equal("complete", transition.Kind);
        Assert.Equal(fixture.Store.Candidates[1].Definition.RetentionId, transition.Id);
        var log = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.IsType<RetainedGitReferenceIntegrityException>(log.Exception);
        Assert.Equal("Retained Git reference {RetentionId} failed a durable integrity check", log.Template);
        Assert.Equal(fixture.Store.Candidates[0].Definition.RetentionId, log.Values["RetentionId"]);
        // The continuation cursor is published despite diagnostics failure, not left at the corrupt first candidate.
        var cursor = typeof(RetainedGitReferenceReaper).GetField("_resumeAfter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(cursor);
        Assert.Equal(fixture.Store.Candidates[1].Cursor, cursor.GetValue(reaper));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("ordinary")]
    [InlineData("cancellation")]
    public async Task DiagnosticLog_OriginalCallerCancellationStillPropagatesWithoutRetry(string fault)
    {
        using var fixture = CreateFixture(GitMode.HangingInspection, commandTimeoutSeconds: 30);
        var definition = fixture.Store.Current.Definition;
        var logger = new DiagnosticProbeLogger(fault);
        var options = DiagnosticOptions();
        options.CommandTimeoutSeconds = 30;
        using var reaper = CreateDiagnosticReaper(fixture.Store, new MultiJobStore([CreateJobSnapshot(definition)]), fixture.Services, logger, options);
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sweep = reaper.SweepAsync(cancellation.Token);
        try
        {
            await fixture.Git.WaitForInspectStartedAsync(deadline.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep);
            Assert.Equal(0, fixture.Store.ScheduleRetryCalls);
            Assert.Equal(0, fixture.Store.ManualRecoveryCalls);
            Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, fixture.Store.Current.Status);
            Assert.Empty(logger.Entries);
        }
        finally
        {
            cancellation.Cancel();
            try { await sweep.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData("none", "disabled")]
    [InlineData("ordinary", "disabled")]
    [InlineData("cancellation", "disabled")]
    [InlineData("none", "completed")]
    [InlineData("ordinary", "completed")]
    [InlineData("cancellation", "completed")]
    [InlineData("none", "sweep-error")]
    [InlineData("ordinary", "sweep-error")]
    [InlineData("cancellation", "sweep-error")]
    public async Task DiagnosticLog_HostedDiagnosticsCannotFaultOrEndTheSweepLoop(string fault, string path)
    {
        var definition = CreateDefinition("agent/log-host", Now.AddMinutes(-1), Guid.NewGuid());
        var inner = new ScenarioStore(CreateSnapshot(definition));
        var original = new IOException("list-unavailable");
        var store = new DiagnosticProbeStore(inner) { FirstListFailure = path == "sweep-error" ? original : null, HoldSecondList = true };
        var jobs = new InitializationGateJobStore(new ConcurrentQueue<string>(), initiallyReleased: true);
        using var services = CreateServices(new MissingGitTool());
        var options = DiagnosticOptions();
        options.Enabled = path != "disabled";
        var logger = new DiagnosticProbeLogger(fault);
        using var reaper = CreateDiagnosticReaper(store, jobs, services, logger, options);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await reaper.StartAsync(CancellationToken.None);
        var execution = reaper.ExecuteTask;
        Assert.NotNull(execution);
        try
        {
            if (path == "disabled")
            {
                await execution.WaitAsync(deadline.Token);
                Assert.Equal(0, jobs.InitializeCalls);
                Assert.Equal(0, store.ListCalls);
            }
            else
            {
                // A faulted execution wins immediately; no polling or restart masks that fault.
                var winner = await Task.WhenAny(execution, store.SecondListEntered.Task).WaitAsync(deadline.Token);
                Assert.Same(store.SecondListEntered.Task, winner);
                Assert.False(execution.IsCompleted);
                Assert.Equal(1, jobs.InitializeCalls);
            }
            var entries = logger.Entries.ToArray();
            if (path == "completed")
            {
                // Missing Job admission quarantines the first row; its recovery log is also preserved.
                Assert.Equal(2, entries.Length);
                Assert.Equal("Retained Git reference {RetentionId} drifted from its durable Job approval identity", entries[0].Template);
                var log = entries[1];
                Assert.Equal(LogLevel.Information, log.Level);
                Assert.Null(log.Exception);
                Assert.Equal("Retained Git reference sweep completed: examined={Examined}, completed={Completed}, missing={Missing}, retried={Retried}, manualRecovery={ManualRecovery}, conflicts={Conflicts}, integrityErrors={IntegrityErrors}", log.Template);
                Assert.Equal(1, log.Values["Examined"]);
                Assert.Equal(1, log.Values["ManualRecovery"]);
                Assert.Equal(1, inner.ManualRecoveryCalls);
            }
            else
            {
                var log = Assert.Single(entries);
                Assert.Equal(path == "disabled" ? LogLevel.Information : LogLevel.Error, log.Level);
                Assert.Equal(path == "disabled" ? "CommitOnly retained Git reference reaper is disabled" : "Retained Git reference sweep failed; the next bounded sweep will retry", log.Template);
                Assert.Same(path == "disabled" ? null : original, log.Exception);
                Assert.Equal(0, inner.ClaimCalls);
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await reaper.StopAsync(stop.Token);
            // StopAsync alone may suppress the background fault; always await/observe ExecuteTask.
            try { await execution.WaitAsync(stop.Token); } catch (Exception) when (execution.IsFaulted) { }
        }
        Assert.True(execution.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("out-of-memory", false)]
    [InlineData("stack-overflow", false)]
    [InlineData("out-of-memory", true)]
    [InlineData("stack-overflow", true)]
    public async Task DiagnosticLog_FatalProviderExceptionsAreNotConvertedToSuccessfulRecovery(string fault, bool manual)
    {
        var definition = CreateDefinition("agent/log-fatal", Now.AddMinutes(-1), Guid.NewGuid());
        var store = new ScenarioStore(CreateSnapshot(definition));
        IAgentJobStore jobs = manual ? new MultiJobStore([]) : new DiagnosticFailureJobStore(new IOException("read-failed"));
        using var services = CreateServices(new MissingGitTool());
        var logger = new DiagnosticProbeLogger(fault);
        using var reaper = CreateDiagnosticReaper(store, jobs, services, logger);
        var exception = await Record.ExceptionAsync(() => reaper.SweepAsync(CancellationToken.None));
        Assert.Same(logger.Failure, exception);
        Assert.Equal(0, store.ManualRecoveryCalls);
        Assert.Equal(0, store.ScheduleRetryCalls);
        Assert.Equal(RetainedGitReferenceStatus.DeletionDispatched, store.Current.Status);
    }

    private static AgentCommitRetentionOptions DiagnosticOptions() => new()
    {
        Enabled = true,
        BatchSize = 1,
        QueryPageSize = 1,
        MaxAttempts = 20,
        DispatchRecoveryDelaySeconds = 120,
        CommandTimeoutSeconds = 5,
        PollIntervalSeconds = 1
    };

    private static RetainedGitReferenceReaper CreateDiagnosticReaper(IRetainedGitReferenceStore store,
        IAgentJobStore jobs, ServiceProvider services, ILogger<RetainedGitReferenceReaper> logger,
        AgentCommitRetentionOptions? options = null) => new(store, jobs,
            services.GetRequiredService<IServiceScopeFactory>(), options ?? DiagnosticOptions(), new FixedTimeProvider(Now), logger);

    private sealed record DiagnosticLogEntry(LogLevel Level, Exception? Exception, string Template, Dictionary<string, object?> Values);

    private sealed class DiagnosticProbeLogger(string fault) : ILogger<RetainedGitReferenceReaper>
    {
        public ConcurrentQueue<DiagnosticLogEntry> Entries { get; } = new();
        // Synthetic fatal exceptions test filters; these do not exhaust memory or recurse the stack.
        public Exception? Failure { get; } = fault switch
        {
            "none" => null,
            "ordinary" => new InvalidOperationException("diagnostic-provider-failed"),
            "cancellation" => new OperationCanceledException(new CancellationToken(canceled: true)),
            "out-of-memory" => new OutOfMemoryException("synthetic-provider-failure"),
            "stack-overflow" => new StackOverflowException("synthetic-provider-failure"),
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(p => p.Key, p => p.Value);
            Entries.Enqueue(new DiagnosticLogEntry(logLevel, exception, (string)values["{OriginalFormat}"]!, values));
            if (Failure is not null) throw Failure;
        }
    }

    private sealed class DiagnosticFailureJobStore(Exception failure) : IAgentJobStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) => Task.FromException<IReadOnlyList<AgentJobSnapshot>>(failure);
        public Task SaveAsync(AgentJobSnapshot value, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class DiagnosticProbeStore(ScenarioStore inner) : IRetainedGitReferenceStore
    {
        public bool RetryConflict { get; init; }
        public bool HoldSecondList { get; init; }
        public Exception? FirstListFailure { get; init; }
        public TaskCompletionSource<bool>? WriteCompletion { get; init; }
        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondListEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ListCalls { get; private set; }
        public int ManualCalls { get; private set; }
        public int RetryCalls { get; private set; }
        public async Task<IReadOnlyList<RetainedGitReferenceSnapshot>> ListReadyAsync(RetainedGitReferenceCursor? after, DateTimeOffset now, int pageSize, CancellationToken token)
        {
            ListCalls++;
            if (ListCalls == 1 && FirstListFailure is not null) throw FirstListFailure;
            if (ListCalls == 2 && HoldSecondList)
            {
                SecondListEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return await inner.ListReadyAsync(after, now, pageSize, token);
        }
        public Task<RetainedGitReferenceSnapshot?> TryClaimDeletionAsync(Guid id, long revision, DateTimeOffset now, DateTimeOffset recoveryAt, CancellationToken token) => inner.TryClaimDeletionAsync(id, revision, now, recoveryAt, token);
        public Task<bool> TryCompleteAsync(Guid id, long revision, DateTimeOffset now, string code, CancellationToken token) => inner.TryCompleteAsync(id, revision, now, code, token);
        public Task<bool> TryMarkManualRecoveryAsync(Guid id, long revision, DateTimeOffset now, string code, CancellationToken token)
        {
            ManualCalls++;
            WriteEntered.TrySetResult();
            return WriteCompletion?.Task ?? inner.TryMarkManualRecoveryAsync(id, revision, now, code, token);
        }
        public Task<bool> TryScheduleRetryAsync(Guid id, long revision, DateTimeOffset now, DateTimeOffset nextAt, string code, CancellationToken token)
        {
            RetryCalls++;
            WriteEntered.TrySetResult();
            return WriteCompletion?.Task ?? (RetryConflict ? Task.FromResult(false) : inner.TryScheduleRetryAsync(id, revision, now, nextAt, code, token));
        }
        public Task<RetainedGitReferenceRegistrationResult> RegisterAsync(RetainedGitReferenceDefinition definition, CancellationToken token) => throw new NotSupportedException();
        public Task<RetainedGitReferenceHealthSnapshot> GetHealthAsync(DateTimeOffset now, int limit, CancellationToken token) => throw new NotSupportedException();
    }
}
