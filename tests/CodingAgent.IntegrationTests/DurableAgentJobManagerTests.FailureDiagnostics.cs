using System.Collections.Concurrent;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed partial class DurableAgentJobManagerTests
{
    [Fact]
    public Task FailureDiagnostics_SentinelThrowingLoggerCannotStrandTerminalRun() =>
        AssertFailureDiagnosticSettlementAsync("throw", "process", cancel: false);

    public static IEnumerable<object[]> FailureDiagnosticHealthyCases()
    {
        foreach (var kind in new[] { "process", "ordinary", "denied", "expired", "queue-full", "capacity-timeout" })
        foreach (var cancel in new[] { false, true })
            yield return [kind, cancel];
    }

    public static IEnumerable<object[]> FailureDiagnosticFaultCases()
    {
        foreach (var mode in new[] { "throw", "cancel", "factory-sink", "factory-filter" })
        foreach (var healthy in FailureDiagnosticHealthyCases())
            yield return [mode, healthy[0], healthy[1]];
    }

    [Theory]
    [MemberData(nameof(FailureDiagnosticHealthyCases))]
    public Task FailureDiagnostics_HealthyRetainsOriginalDiagnosticAndPublicProjection(string kind, bool cancel) =>
        AssertFailureDiagnosticSettlementAsync("healthy", kind, cancel);

    [Theory]
    [MemberData(nameof(FailureDiagnosticFaultCases))]
    public Task FailureDiagnostics_PublicHostSettlesDespiteDiagnosticFault(string mode, string kind, bool cancel) =>
        AssertFailureDiagnosticSettlementAsync(mode, kind, cancel);

    private async Task AssertFailureDiagnosticSettlementAsync(string mode, string kind, bool cancel)
    {
        Exception failure = kind switch
        {
            "process" => new CommandProcessOutcomeIndeterminateException("Process outcome still requires recovery."),
            "ordinary" => new InvalidOperationException("Ordinary execution failure."),
            "denied" => CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus.Denied),
            "expired" => CreateRecoveryGraphRejection(DurableCommandApprovalResolutionStatus.Expired),
            "queue-full" => new AgentPromptMemoryAdmissionRejectedException(AgentPromptMemoryAdmissionFailure.QueueFull, 31337, 19),
            "capacity-timeout" => new AgentPromptMemoryAdmissionRejectedException(AgentPromptMemoryAdmissionFailure.CapacityTimeout, 31337, 19),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var manual = kind == "process";
        var overload = failure as AgentPromptMemoryAdmissionRejectedException;
        var expectedMessage = manual ? "ManualRecovery required; automatic replay is blocked. " + failure.Message
            : overload?.PublicMessage ?? failure.Message;
        var target = manual ? RunAttemptStatus.ManualRecovery : RunAttemptStatus.Failed;
        var probe = new FailureDiagnosticProbe();
        using var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new FailureDiagnosticProvider(new FailureDiagnosticLogger("healthy", probe)));
            if (mode is "factory-sink" or "factory-filter")
                builder.AddProvider(new FailureDiagnosticFaultProvider(new FailureDiagnosticLogger(mode, probe)));
            if (mode == "factory-filter")
                builder.AddFilter<FailureDiagnosticFaultProvider>((_, level) =>
                {
                    // Filter only after the healthy provider observed this terminal diagnostic.
                    // This uses LoggerFactory's real provider/filter dispatch, not a fake factory.
                    if (level == LogLevel.Error && !probe.Diagnostics.IsEmpty)
                    {
                        Interlocked.Increment(ref probe.Faults);
                        throw new IOException("Injected terminal diagnostic filter failure.");
                    }
                    return true;
                });
        });
        var logger = mode.StartsWith("factory-", StringComparison.Ordinal)
            ? factory.CreateLogger<AgentJobManager>() : new FailureDiagnosticLogger(mode, probe);
        var store = new InMemoryDurableLeaseStore();
        var journal = new RecordingApprovalJournalRepository();
        var workspaces = new CountingWorkspaceManager();
        var orchestrator = new ProcessUncertaintyOrchestrator(failure);
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = CreateFailureDiagnosticManager(services, store, journal, logger);
        await manager.StartAsync(CancellationToken.None);
        Guid jobId = default;
        try
        {
            jobId = (await manager.CreateAsync(CreateRequest(), null, CancellationToken.None)).JobId;
            await orchestrator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(orchestrator.Release.Task.IsCompleted);
            Assert.Empty(probe.Diagnostics);
            Assert.Equal(0, workspaces.FinalizationCalls);
            Assert.Equal(0, workspaces.QuarantineCalls);
            if (cancel)
                Assert.True((await manager.CancelAsync(jobId, CancellationToken.None))?.CancellationRequested);
            orchestrator.Release.TrySetResult();
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The diagnostic is reached only after authoritative run/workspace settlement.
            Assert.Equal(target, journal.Status);
            Assert.Equal(target, journal.FinalizationTarget);
            Assert.Equal(manual ? 1 : 0, workspaces.QuarantineCalls);
            Assert.Equal(manual ? 0 : 1, workspaces.FinalizationCalls);
            var terminal = await WaitForStoredAsync(store, jobId, snapshot => snapshot.Job.IsTerminal &&
                snapshot.Events.Any(e => e.Progress.EventType is "job.failed" or "job.manual-recovery-required"),
                TimeSpan.FromSeconds(10));
            Assert.Equal(AgentJobStatus.Failed, terminal.Job.Status);
            Assert.Equal(AgentRunStatus.Failed, terminal.Job.RunStatus);
            Assert.Equal(cancel, terminal.Job.CancellationRequested);
            Assert.Equal(expectedMessage, terminal.Job.FailureReason);
            Assert.Equal(expectedMessage, terminal.Job.CurrentMessage);
            Assert.Equal(expectedMessage, terminal.Job.Result?.FailureReason);
            Assert.Equal(overload?.FailureCode, terminal.Job.FailureCode);
            Assert.Equal(overload?.RetryAfterSeconds, terminal.Job.RetryAfterSeconds);
            Assert.Equal(overload?.FailureCode, terminal.Job.Result?.FailureCode);
            Assert.Equal(overload?.RetryAfterSeconds, terminal.Job.Result?.RetryAfterSeconds);
            Assert.NotNull(terminal.Job.CompletedAt);
            var progress = Assert.Single(terminal.Events, e => e.Progress.EventType ==
                (manual ? "job.manual-recovery-required" : "job.failed")).Progress;
            Assert.Equal(expectedMessage, progress.Message);
            Assert.Equal(overload?.FailureCode, progress.FailureCode);
            Assert.Equal(overload?.RetryAfterSeconds, progress.RetryAfterSeconds);
            Assert.DoesNotContain(terminal.Events, e => e.Progress.EventType ==
                (manual ? "job.failed" : "job.manual-recovery-required"));
            Assert.DoesNotContain(terminal.Events, e => e.Progress.EventType is
                "job.completed" or "job.cancelled" or "job.source-lease-recovery-scheduled");
            Assert.Equal(0, workspaces.DeleteCalls);
            Assert.Equal(0, workspaces.ArchiveCalls);
            Assert.Equal(1, orchestrator.CallCount);
            Assert.NotNull(orchestrator.Context);
            Assert.True(orchestrator.Context.DeferWorkspaceCleanupToHost);
            var diagnostic = Assert.Single(probe.Diagnostics);
            Assert.Same(failure, diagnostic.Exception);
            Assert.Equal($"Background agent job {jobId} failed", diagnostic.Message);
            Assert.Equal(mode == "healthy" ? 0 : 1, Volatile.Read(ref probe.Faults));
            if (overload is not null)
                Assert.DoesNotContain("31337", terminal.Job.FailureReason);
            if (manual)
            {
                var quarantine = Assert.Single(workspaces.Quarantines);
                Assert.Equal(orchestrator.Context.RunAttemptId, quarantine.Context.RunAttemptId);
                Assert.Equal(orchestrator.Context.RunAttemptId, quarantine.Lease.RunAttemptId);
                Assert.Contains("ManualRecovery", (await Assert.ThrowsAsync<InvalidOperationException>(
                    () => manager.RetryAsync(jobId, CancellationToken.None))).Message);
            }
        }
        finally
        {
            orchestrator.Release.TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }
        // StopAsync can suppress an execution fault; inspect the actual background task as well.
        Assert.NotNull(manager.ExecuteTask);
        Assert.True(manager.ExecuteTask.IsCompleted);
        Assert.False(manager.ExecuteTask.IsFaulted);
        using var reloaded = CreateManager(services, store, "failure-diagnostic-reload",
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" }, actionJournalRepository: journal);
        var recovered = await reloaded.GetAsync(jobId, CancellationToken.None);
        Assert.Equal(AgentJobStatus.Failed, recovered?.Status);
        Assert.Equal(expectedMessage, recovered?.FailureReason);
        Assert.Equal(overload?.FailureCode, recovered?.FailureCode);
        Assert.Equal(overload?.RetryAfterSeconds, recovered?.RetryAfterSeconds);
        if (manual)
            Assert.Contains("ManualRecovery", (await Assert.ThrowsAsync<InvalidOperationException>(
                () => reloaded.RetryAsync(jobId, CancellationToken.None))).Message);
        Assert.Equal(1, orchestrator.CallCount);
        Assert.Single(probe.Diagnostics);
        Assert.Equal(manual ? 1 : 0, workspaces.QuarantineCalls);
        Assert.Equal(manual ? 0 : 1, workspaces.FinalizationCalls);
    }

    private static AgentJobManager CreateFailureDiagnosticManager(ServiceProvider services, IAgentJobStore store,
        IActionJournalRepository journal, ILogger<AgentJobManager> logger) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), store, logger, new AgentJobOptions
        {
            MaxConcurrentJobs = 1, MaxQueueDepth = 10, MaxEventsPerJob = 100,
            LeaseDurationSeconds = 10, LeaseHeartbeatSeconds = 1,
            DurablePollIntervalMilliseconds = 10, ShutdownDrainSeconds = 0,
            WorkerId = "failure-diagnostic-node"
        }, workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            actionJournalOptions: new AgentActionJournalOptions { Provider = "SqlServer" },
            actionJournalRepository: journal,
            llmRunFinalizationStore: new RecordingLlmRunFinalizationStore(),
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);

    private sealed class FailureDiagnosticProbe
    {
        public ConcurrentQueue<(Exception? Exception, string Message)> Diagnostics { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Faults;
    }

    private sealed class FailureDiagnosticLogger(string mode, FailureDiagnosticProbe probe) : ILogger<AgentJobManager>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error) return;
            var message = formatter(state, exception);
            if (!message.StartsWith("Background agent job ", StringComparison.Ordinal)) return;
            if (!mode.StartsWith("factory-", StringComparison.Ordinal))
            {
                probe.Diagnostics.Enqueue((exception, message));
                probe.Entered.TrySetResult();
            }
            if (mode is "throw" or "factory-sink")
            {
                Interlocked.Increment(ref probe.Faults);
                throw new IOException("Injected terminal diagnostic sink failure.");
            }
            if (mode == "cancel")
            {
                Interlocked.Increment(ref probe.Faults);
                throw new OperationCanceledException("Injected terminal diagnostic cancellation.");
            }
        }
    }

    private sealed class FailureDiagnosticProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }

    private sealed class FailureDiagnosticFaultProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }
}
