using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public Task ReceiptRecoveryDiagnostics_SentinelMetricFaultCannotStrandRecovery() =>
        AssertReceiptRecoveryDiagnosticsAsync(false, "occurrence", "io");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReceiptRecoveryDiagnostics_HealthyPreservesRecoveryAndExhaustion(bool exhaust) =>
        AssertReceiptRecoveryDiagnosticsAsync(exhaust, "none", "none");

    public static IEnumerable<object[]> ReceiptRecoveryDiagnosticFaultCases()
    {
        foreach (var exhaust in new[] { false, true })
        {
            var boundaries = exhaust
                ? new[] { "occurrence", "delay", "schedule-log", "exhausted", "exhaust-log" }
                : new[] { "occurrence", "delay", "schedule-log" };
            foreach (var boundary in boundaries)
            foreach (var fault in boundary.EndsWith("-log", StringComparison.Ordinal)
                ? new[] { "io", "cancel", "factory-sink", "factory-filter" }
                : new[] { "io", "cancel" })
                yield return [exhaust, boundary, fault];
            yield return [exhaust, "all", "io"];
        }
    }

    [Theory]
    [MemberData(nameof(ReceiptRecoveryDiagnosticFaultCases))]
    public Task ReceiptRecoveryDiagnostics_PublicHostSurvivesDiagnosticFault(
        bool exhaust, string boundary, string fault) =>
        AssertReceiptRecoveryDiagnosticsAsync(exhaust, boundary, fault);

    private async Task AssertReceiptRecoveryDiagnosticsAsync(bool exhaust, string boundary, string fault)
    {
        var probe = new ReceiptRecoveryDiagnosticProbe(boundary, fault);
        using var listener = probe.Listen();
        using var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new ReceiptRecoveryRecordingProvider(
                new ReceiptRecoveryDiagnosticLogger(probe, record: true, inject: false)));
            if (fault.StartsWith("factory-", StringComparison.Ordinal))
                builder.AddProvider(new ReceiptRecoveryFaultProvider(
                    new ReceiptRecoveryDiagnosticLogger(probe, record: false, inject: true)));
            if (fault == "factory-filter")
                builder.AddFilter<ReceiptRecoveryFaultProvider>((_, level) =>
                {
                    if (probe.TakeFilterFault(level)) probe.ThrowFault(probe.LastLogBoundary);
                    return true;
                });
        });
        var logger = fault.StartsWith("factory-", StringComparison.Ordinal)
            ? factory.CreateLogger<AgentJobManager>()
            : new ReceiptRecoveryDiagnosticLogger(probe, record: true, inject: true);
        var store = new InMemoryDurableLeaseStore();
        var journal = new RecordingApprovalJournalRepository();
        var workspaces = new CountingWorkspaceManager();
        var orchestrator = new ReceiptRecoveryDiagnosticOrchestrator(exhaust);
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateReceiptRecoveryDiagnosticManager(services, store, journal, logger, "receipt-diagnostic-first");
        Guid jobId = default;
        DateTimeOffset? scheduledAt = null;
        await manager.StartAsync(CancellationToken.None);
        try
        {
            jobId = (await manager.CreateAsync(CreateRequest(), null, CancellationToken.None)).JobId;
            await orchestrator.Entered[0].Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(orchestrator.Release[0].Task.IsCompleted);
            Assert.Empty(probe.Measurements);
            Assert.Empty(probe.Logs);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
            orchestrator.Release[0].TrySetResult();
            await probe.FirstMeasurement.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var scheduled = await WaitForStoredAsync(store, jobId, snapshot =>
                snapshot.Job.NextAttemptAt is not null && !store.HasActiveLease(jobId) &&
                snapshot.Events.Any(e => e.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled"),
                TimeSpan.FromSeconds(10));
            Assert.Equal(AgentJobStatus.Running, scheduled.Job.Status);
            Assert.Equal(AgentRunStatus.Planning, scheduled.Job.RunStatus);
            Assert.False(scheduled.Job.CancellationRequested);
            Assert.Equal(1, scheduled.Job.DeveloperReceiptSigningRecoveryCount);
            Assert.Null(scheduled.Job.Result);
            Assert.Null(scheduled.Job.CompletedAt);
            Assert.Null(scheduled.Job.FailureReason);
            Assert.Null(scheduled.Job.FailureCode);
            Assert.Null(scheduled.Job.RetryAfterSeconds);
            Assert.Equal(RunAttemptStatus.Running, journal.Status);
            Assert.Null(journal.FinalizationTarget);
            Assert.Empty(journal.Transitions);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.Equal(1, Assert.Single(scheduled.Events, e =>
                e.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled").Progress.Attempt);
            Assert.DoesNotContain(scheduled.Events, e => e.Progress.EventType is
                "job.failed" or "job.manual-recovery-required" or "job.cancelled" or "job.completed");
            scheduledAt = Assert.IsType<DateTimeOffset>(scheduled.Job.NextAttemptAt);
            Assert.True(scheduledAt > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20));
        }
        finally
        {
            orchestrator.Release[0].TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }
        AssertReceiptDiagnosticWorkerStopped(manager);
        using var takeover = CreateReceiptRecoveryDiagnosticManager(services, store, journal, logger, "receipt-diagnostic-takeover");
        var pending = await takeover.GetAsync(jobId, CancellationToken.None);
        Assert.NotNull(pending);
        Assert.Equal(AgentJobStatus.Running, pending.Status);
        Assert.Equal(1, pending.DeveloperReceiptSigningRecoveryCount);
        Assert.Equal(scheduledAt, pending.NextAttemptAt);
        Assert.False(store.HasActiveLease(jobId));
        // Only the existing in-memory test store makes the persisted delay due; production timing is unchanged.
        store.MakeNextAttemptDue(jobId);
        await takeover.StartAsync(CancellationToken.None);
        try
        {
            await orchestrator.Entered[1].Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(orchestrator.Release[1].Task.IsCompleted);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
            var contexts = orchestrator.Contexts.ToArray();
            Assert.Equal(2, contexts.Length);
            Assert.Equal(contexts[0].RunAttemptId, contexts[1].RunAttemptId);
            Assert.Equal(contexts[0].RunId, contexts[1].RunId);
            Assert.Equal(contexts[0].AttemptNo, contexts[1].AttemptNo);
            Assert.All(contexts, context => Assert.True(context.DeferWorkspaceCleanupToHost));
            Assert.True(store.HighestFencingToken >= 2);
            orchestrator.Release[1].TrySetResult();
            var terminal = await WaitForStoredAsync(store, jobId, snapshot => snapshot.Job.IsTerminal &&
                snapshot.Events.Any(e => e.Progress.EventType == (exhaust ? "job.manual-recovery-required" : "job.completed")),
                TimeSpan.FromSeconds(10));
            Assert.Equal(exhaust ? AgentJobStatus.Failed : AgentJobStatus.Succeeded, terminal.Job.Status);
            Assert.Equal(exhaust ? AgentRunStatus.Failed : AgentRunStatus.Succeeded, terminal.Job.RunStatus);
            Assert.Equal(terminal.Job.RunStatus, terminal.Job.Result?.Status);
            Assert.Equal(contexts[0].RunId, terminal.Job.Result?.RunId);
            Assert.Equal(exhaust ? 2 : 1, terminal.Job.DeveloperReceiptSigningRecoveryCount);
            Assert.False(terminal.Job.CancellationRequested);
            Assert.Null(terminal.Job.NextAttemptAt);
            Assert.Null(terminal.Job.FailureCode);
            Assert.Null(terminal.Job.RetryAfterSeconds);
            Assert.NotNull(terminal.Job.CompletedAt);
            Assert.Equal(exhaust ? RunAttemptStatus.ManualRecovery : RunAttemptStatus.Succeeded, journal.Status);
            Assert.Equal(journal.Status, journal.FinalizationTarget);
            Assert.Equal(exhaust ? 1 : 0, workspaces.QuarantineCalls);
            Assert.Equal(exhaust ? 0 : 1, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
            Assert.Equal(2, orchestrator.CallCount);
            Assert.Equal(2, store.RunClaimCount);
            Assert.Single(terminal.Events, e => e.Progress.EventType == "job.developer-receipt-signing-recovery-scheduled");
            Assert.Single(terminal.Events, e => e.Progress.EventType == (exhaust ? "job.manual-recovery-required" : "job.completed"));
            Assert.DoesNotContain(terminal.Events, e => e.Progress.EventType is "job.failed" or "job.cancelled" or "job.source-lease-recovery-scheduled");
            if (exhaust)
            {
                Assert.Equal(2, Assert.Single(terminal.Events, e =>
                    e.Progress.EventType == "job.developer-receipt-signing-recovery-exhausted").Progress.Attempt);
                Assert.DoesNotContain(terminal.Events, e => e.Progress.EventType == "job.completed");
                Assert.Contains("ManualRecovery", terminal.Job.FailureReason);
                Assert.Equal(terminal.Job.FailureReason, terminal.Job.Result?.FailureReason);
                Assert.Equal(terminal.Job.FailureReason, terminal.Job.CurrentMessage);
                Assert.Equal(contexts[0].RunAttemptId, Assert.Single(workspaces.Quarantines).Context.RunAttemptId);
                Assert.Contains("ManualRecovery", (await Assert.ThrowsAsync<InvalidOperationException>(
                    () => takeover.RetryAsync(jobId, CancellationToken.None))).Message);
            }
            else
            {
                Assert.DoesNotContain(terminal.Events, e => e.Progress.EventType is
                    "job.manual-recovery-required" or "job.developer-receipt-signing-recovery-exhausted");
                Assert.Null(terminal.Job.FailureReason);
            }
        }
        finally
        {
            orchestrator.Release[1].TrySetResult();
            await takeover.StopAsync(CancellationToken.None);
        }
        AssertReceiptDiagnosticWorkerStopped(takeover);
        using var reloaded = CreateManager(services, store, "receipt-diagnostic-terminal-reload",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" }, actionJournalRepository: journal);
        var recovered = await reloaded.GetAsync(jobId, CancellationToken.None);
        Assert.Equal(exhaust ? AgentJobStatus.Failed : AgentJobStatus.Succeeded, recovered?.Status);
        Assert.Equal(exhaust ? 2 : 1, recovered?.DeveloperReceiptSigningRecoveryCount);
        Assert.Null(recovered?.NextAttemptAt);
        if (exhaust)
            Assert.Contains("ManualRecovery", (await Assert.ThrowsAsync<InvalidOperationException>(
                () => reloaded.RetryAsync(jobId, CancellationToken.None))).Message);
        Assert.Equal(2, orchestrator.CallCount);
        Assert.Equal(2, store.RunClaimCount);
        probe.AssertRecorded(exhaust, jobId, orchestrator.Contexts.First().RunAttemptId);
    }

    private static void AssertReceiptDiagnosticWorkerStopped(AgentJobManager manager)
    {
        Assert.NotNull(manager.ExecuteTask);
        Assert.True(manager.ExecuteTask.IsCompleted);
        Assert.False(manager.ExecuteTask.IsFaulted);
    }

    private static AgentJobManager CreateReceiptRecoveryDiagnosticManager(ServiceProvider services, IAgentJobStore store,
        IActionJournalRepository journal, ILogger<AgentJobManager> logger, string workerId) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), store, logger, new AgentJobOptions
        {
            MaxConcurrentJobs = 1, MaxQueueDepth = 10, MaxEventsPerJob = 100,
            LeaseDurationSeconds = 10, LeaseHeartbeatSeconds = 1, DurablePollIntervalMilliseconds = 10,
            ShutdownDrainSeconds = 0, WorkerId = workerId,
            DeveloperReceiptSigningRecoveryInitialBackoffSeconds = 30,
            DeveloperReceiptSigningRecoveryMaxBackoffSeconds = 30,
            DeveloperReceiptSigningRecoveryMaxAttempts = 1, DeveloperReceiptSigningRecoveryJitterRatio = 0
        }, workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" }, actionJournalRepository: journal,
            llmRunFinalizationStore: new RecordingLlmRunFinalizationStore(),
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

    private sealed class ReceiptRecoveryDiagnosticOrchestrator(bool exhaust) : IAgentOrchestrator
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);
        public ConcurrentQueue<AgentRunExecutionContext> Contexts { get; } = new();
        public TaskCompletionSource[] Entered { get; } = [NewSignal(), NewSignal()];
        public TaskCompletionSource[] Release { get; } = [NewSignal(), NewSignal()];
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable context required.");
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter reporter, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Durable context required.");
        public async Task<AgentRunResult> RunAsync(AgentRunRequest request, AgentRunExecutionContext context,
            IAgentRunProgressReporter reporter, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            if (index >= 2) throw new InvalidOperationException("Unexpected additional orchestration.");
            Contexts.Enqueue(context);
            Entered[index].TrySetResult();
            await Release[index].Task;
            if (index == 0 || exhaust) throw new DeveloperReceiptSigningUnavailableException();
            return new AgentRunResult { RunId = context.RunId, Status = AgentRunStatus.Succeeded, CompletedAt = DateTimeOffset.UtcNow };
        }
    }

    private sealed class ReceiptRecoveryDiagnosticProbe(string boundary, string fault)
    {
        public ConcurrentQueue<(string Boundary, double Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = new();
        public ConcurrentQueue<(string Boundary, LogLevel Level, Exception? Exception, Dictionary<string, object?> State)> Logs { get; } = new();
        public ConcurrentQueue<string> Faults { get; } = new();
        public TaskCompletionSource FirstMeasurement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string LastLogBoundary = "none";
        private int _filterArmed;
        public bool ShouldFault(string current) => boundary == "all" || boundary == current;
        public void ThrowFault(string current)
        {
            Faults.Enqueue(current);
            if (fault == "cancel") throw new OperationCanceledException("Injected receipt recovery diagnostic cancellation.");
            throw new IOException("Injected receipt recovery diagnostic failure.");
        }
        public bool TakeFilterFault(LogLevel level) =>
            level == (LastLogBoundary == "schedule-log" ? LogLevel.Warning : LogLevel.Error) &&
            Interlocked.Exchange(ref _filterArmed, 0) == 1;
        public void RecordLog<TState>(string current, LogLevel level, Exception? exception, TState state)
        {
            Logs.Enqueue((current, level, exception, ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(x => x.Key, x => x.Value)));
            LastLogBoundary = current;
            if (fault == "factory-filter" && ShouldFault(current)) Interlocked.Exchange(ref _filterArmed, 1);
        }
        public void MaybeFaultLog(string current)
        {
            if (fault != "factory-filter" && ShouldFault(current)) ThrowFault(current);
        }
        public MeterListener Listen()
        {
            var instruments = new Dictionary<Instrument, string>
            {
                [AgentDiagnostics.DeveloperReceiptSigningRecoveries] = "occurrence",
                [AgentDiagnostics.DeveloperReceiptSigningRecoveryDelayMilliseconds] = "delay",
                [AgentDiagnostics.DeveloperReceiptSigningRecoveryExhausted] = "exhausted"
            };
            var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, owner) =>
            {
                if (instruments.ContainsKey(instrument)) owner.EnableMeasurementEvents(instrument);
            };
            void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var current = instruments[instrument];
                Measurements.Enqueue((current, value, tags.ToArray()));
                FirstMeasurement.TrySetResult();
                if (ShouldFault(current)) ThrowFault(current);
            }
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.Start();
            return listener;
        }
        public void AssertRecorded(bool exhaust, Guid jobId, Guid runAttemptId)
        {
            var measurements = Measurements.ToArray();
            Assert.Equal(exhaust ? 4 : 2, measurements.Length);
            var occurrences = measurements.Where(m => m.Boundary == "occurrence").ToArray();
            Assert.Equal(exhaust ? 2 : 1, occurrences.Length);
            Assert.All(occurrences, m => { Assert.Equal(1d, m.Value); Assert.Empty(m.Tags); });
            var delay = Assert.Single(measurements, m => m.Boundary == "delay");
            Assert.Equal(30_000d, delay.Value);
            var attemptTag = Assert.Single(delay.Tags);
            Assert.Equal("attempt", attemptTag.Key);
            Assert.Equal(1, Assert.IsType<int>(attemptTag.Value));
            if (exhaust)
            {
                var exhausted = Assert.Single(measurements, m => m.Boundary == "exhausted");
                Assert.Equal(1d, exhausted.Value);
                Assert.Empty(exhausted.Tags);
            }
            var logs = Logs.ToArray();
            Assert.Equal(exhaust ? 2 : 1, logs.Length);
            foreach (var log in logs)
            {
                var scheduled = log.Boundary == "schedule-log";
                Assert.Null(log.Exception);
                Assert.Equal(scheduled ? LogLevel.Warning : LogLevel.Error, log.Level);
                Assert.Equal(jobId, Assert.IsType<Guid>(log.State["JobId"]));
                Assert.Equal(runAttemptId, Assert.IsType<Guid>(log.State["RunAttemptId"]));
                Assert.Equal(scheduled ? 1 : 2, Assert.IsType<int>(log.State["RecoveryAttempt"]));
                Assert.Equal(scheduled
                    ? "Developer receipt signing is unavailable for durable job {JobId}, run attempt {RunAttemptId}; scheduling fenced recovery attempt {RecoveryAttempt}/{MaximumAttempts} after {DelayMilliseconds} ms"
                    : "Developer receipt signing recovery exhausted for durable job {JobId}, run attempt {RunAttemptId}, observed failure {RecoveryAttempt}; automatic replay is blocked",
                    log.State["{OriginalFormat}"]);
                if (scheduled)
                {
                    Assert.Equal(1, Assert.IsType<int>(log.State["MaximumAttempts"]));
                    Assert.Equal(30_000d, Assert.IsType<double>(log.State["DelayMilliseconds"]));
                }
            }
            string[] expectedFaults = boundary == "none" ? [] : boundary == "all"
                ? (exhaust ? ["occurrence", "schedule-log", "delay", "occurrence", "exhaust-log", "exhausted"]
                    : ["occurrence", "schedule-log", "delay"])
                : Enumerable.Repeat(boundary, exhaust && boundary == "occurrence" ? 2 : 1).ToArray();
            Assert.Equal(expectedFaults, Faults.ToArray());
        }
    }

    private sealed class ReceiptRecoveryDiagnosticLogger(ReceiptRecoveryDiagnosticProbe probe, bool record, bool inject) : ILogger<AgentJobManager>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel is not (LogLevel.Warning or LogLevel.Error)) return;
            var message = formatter(state, exception);
            var current = message.StartsWith("Developer receipt signing is unavailable for durable job ", StringComparison.Ordinal) ? "schedule-log"
                : message.StartsWith("Developer receipt signing recovery exhausted for durable job ", StringComparison.Ordinal) ? "exhaust-log" : null;
            if (current is null) return;
            if (record) probe.RecordLog(current, logLevel, exception, state);
            if (inject) probe.MaybeFaultLog(current);
        }
    }
    private sealed class ReceiptRecoveryRecordingProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }
    private sealed class ReceiptRecoveryFaultProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }
}
