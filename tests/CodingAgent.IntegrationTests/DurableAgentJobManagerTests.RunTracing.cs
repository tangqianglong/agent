using System.Collections.Concurrent;
using System.Diagnostics;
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
    [Theory]
    [InlineData("sample")]
    [InlineData("current-enter")]
    [InlineData("started")]
    [InlineData("stopped")]
    public Task RunTracing_SentinelDiagnosticFailureCannotStopWorker(string boundary) =>
        AssertRunTraceAsync(boundary, "io", "success", false);

    public static IEnumerable<object[]> RunTraceHealthyCases()
    {
        foreach (var sampling in new[] { "healthy", "none", "no-listener" })
            foreach (var outcome in new[] { "success", "failure", "cancel", "manual" })
                foreach (var journaled in new[] { false, true })
                    yield return [sampling, outcome, journaled];
    }

    [Theory]
    [MemberData(nameof(RunTraceHealthyCases))]
    public Task RunTracing_HealthyPreservesOutcomeAndWorkerProgress(string sampling, string outcome, bool journaled) =>
        AssertRunTraceAsync(sampling, "io", outcome, journaled);

    public static IEnumerable<object[]> RunTraceFaultCases()
    {
        foreach (var boundary in new[] { "sample", "current-enter", "started", "stopped", "current-exit", "start-stop", "stop-exit" })
            foreach (var fault in new[] { "io", "oce" })
                foreach (var outcome in new[] { "success", "failure", "cancel", "manual" })
                    foreach (var journaled in new[] { false, true })
                        yield return [boundary, fault, outcome, journaled];
    }

    [Theory]
    [MemberData(nameof(RunTraceFaultCases))]
    public Task RunTracing_PublicWorkerSettlesDespiteTraceFailure(string boundary, string fault, string outcome, bool journaled) =>
        AssertRunTraceAsync(boundary, fault, outcome, journaled);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RunTracing_SourceRevisionExhaustionRequiresManualRecovery(bool journaled) =>
        AssertRunTraceAsync("healthy", "io", "source-revision-exhausted", journaled);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RunTracing_GenericSourceJournalFailureRemainsOrdinaryFailure(bool journaled) =>
        AssertRunTraceAsync("healthy", "io", "source-journal-transient", journaled);

    private async Task AssertRunTraceAsync(string boundary, string fault, string outcome, bool journaled)
    {
        using var parent = new Activity("run-trace-test-parent").Start();
        using var probe = new RunTraceProbe(boundary, fault, parent);
        var manualRecovery = outcome is "manual" or "source-revision-exhausted";
        Exception failure = outcome switch
        {
            "manual" => new CommandProcessOutcomeIndeterminateException("Original run process uncertainty."),
            "source-revision-exhausted" => new InvalidOperationException(
                "Provider wrapper text must not escape.",
                new AggregateException(new SourceIntegrationRevisionExhaustedException())),
            "source-journal-transient" => new SourceIntegrationJournalException(
                "Transient source journal failure."),
            _ => new InvalidOperationException("Original run execution failure.")
        };
        var orchestrator = new RunTraceOrchestrator(outcome, failure);
        var store = new InMemoryDurableLeaseStore();
        var journal = journaled ? new RecordingApprovalJournalRepository() : null;
        var workspaces = new CountingWorkspaceManager();
        await using var services = CreateServices(orchestrator, workspaces: workspaces);
        using var manager = new AgentJobManager(services.GetRequiredService<IServiceScopeFactory>(), store, probe,
            new AgentJobOptions
            {
                MaxConcurrentJobs = 1,
                MaxQueueDepth = 1,
                MaxEventsPerJob = 100,
                LeaseDurationSeconds = 10,
                LeaseHeartbeatSeconds = 1,
                DurablePollIntervalMilliseconds = 10,
                ShutdownDrainSeconds = 0,
                WorkerId = "run-trace-node"
            }, workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            actionJournalOptions: journaled ? new AgentActionJournalOptions { Provider = "SqlServer" } : null,
            actionJournalRepository: journal,
            llmRunFinalizationStore: new RecordingLlmRunFinalizationStore(),
            developerSessionRunFinalizationStore: NoopDeveloperSessionRunFinalizationStore.Instance);
        await manager.StartAsync(CancellationToken.None);
        Guid jobId = default;
        Guid? nextId = null;
        var expectedStatus = outcome switch
        {
            "success" => AgentJobStatus.Succeeded,
            "cancel" => AgentJobStatus.Cancelled,
            _ => AgentJobStatus.Failed
        };
        try
        {
            Assert.Same(parent, Activity.Current);
            jobId = (await manager.CreateAsync(CreateRequest(), null, CancellationToken.None)).JobId;
            await orchestrator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(orchestrator.Release.Task.IsCompleted);
            Assert.Empty(probe.Completions);
            Assert.Equal(0, workspaces.FinalizationCalls);
            if (outcome == "cancel")
                Assert.True((await manager.CancelAsync(jobId, CancellationToken.None))?.CancellationRequested);
            orchestrator.Release.TrySetResult();
            var terminal = await WaitForStoredAsync(store, jobId, s => s.Job.IsTerminal &&
                s.Events.Any(e => e.Progress.EventType is "job.completed" or "job.failed" or "job.cancelled" or "job.manual-recovery-required"),
                TimeSpan.FromSeconds(5));
            Assert.Equal(expectedStatus, terminal.Job.Status);
            Assert.NotNull(terminal.Job.CompletedAt);
            Assert.Equal(outcome == "cancel", terminal.Job.CancellationRequested);
            var eventType = outcome switch
            {
                "success" => "job.completed",
                "cancel" => "job.cancelled",
                "manual" or "source-revision-exhausted" => "job.manual-recovery-required",
                _ => "job.failed"
            };
            var terminalEvent = Assert.Single(terminal.Events, e => e.Progress.EventType == eventType);
            Assert.DoesNotContain(terminal.Events, e => e.Progress.EventType is
                "job.source-lease-recovery-scheduled" or "job.awaiting-approval");
            if (outcome is "failure" or "manual" or "source-revision-exhausted" or "source-journal-transient")
            {
                var message = outcome switch
                {
                    "manual" => "ManualRecovery required; automatic replay is blocked. " + failure.Message,
                    "source-revision-exhausted" =>
                        "ManualRecovery required; automatic replay is blocked. " +
                        SourceIntegrationRevisionExhaustedException.PublicMessage,
                    _ => failure.Message
                };
                var failureCode = outcome == "source-revision-exhausted"
                    ? SourceIntegrationRevisionExhaustedException.FailureCode
                    : null;
                Assert.Equal(message, terminal.Job.FailureReason);
                Assert.Equal(message, terminal.Job.Result?.FailureReason);
                Assert.Equal(failureCode, terminal.Job.FailureCode);
                Assert.Equal(failureCode, terminal.Job.Result?.FailureCode);
                Assert.Equal(failureCode, terminalEvent.Progress.FailureCode);
                Assert.Null(terminal.Job.RetryAfterSeconds);
                Assert.Null(terminal.Job.Result?.RetryAfterSeconds);
                Assert.Null(terminalEvent.Progress.RetryAfterSeconds);
                Assert.Same(failure, Assert.Single(probe.Errors));
                Assert.DoesNotContain("Injected", terminal.Job.FailureReason);
                Assert.DoesNotContain("Provider wrapper", terminal.Job.FailureReason);
            }
            else
            {
                Assert.Empty(probe.Errors);
                if (outcome == "cancel")
                {
                    Assert.Null(terminal.Job.Result);
                    Assert.True(orchestrator.BusinessCancellation.IsCancellationRequested);
                }
                else Assert.Equal(AgentRunStatus.Succeeded, terminal.Job.Result?.Status);
            }
            if (journal is not null)
            {
                var runStatus = outcome switch
                {
                    "success" => RunAttemptStatus.Succeeded,
                    "cancel" => RunAttemptStatus.Cancelled,
                    "manual" or "source-revision-exhausted" => RunAttemptStatus.ManualRecovery,
                    _ => RunAttemptStatus.Failed
                };
                Assert.Equal(runStatus, journal.Status);
                Assert.Equal(runStatus, journal.FinalizationTarget);
                Assert.Equal(manualRecovery ? 0 : 1, workspaces.FinalizationCalls);
                Assert.Equal(manualRecovery ? 1 : 0, workspaces.QuarantineCalls);
                Assert.NotNull(orchestrator.Context);
                Assert.True(orchestrator.Context.DeferWorkspaceCleanupToHost);
            }
            else
            {
                // The same single Worker must claim and finish a subsequent public submission.
                // Terminal persistence alone does not prove the run loop survived Activity.Dispose.
                nextId = (await manager.CreateAsync(CreateRequest(), null, CancellationToken.None)).JobId;
                var next = await WaitForStoredAsync(store, nextId.Value,
                    s => s.Job.Status == AgentJobStatus.Succeeded && s.Events.Any(e => e.Progress.EventType == "job.completed"),
                    TimeSpan.FromSeconds(5));
                Assert.Null(next.Job.FailureReason);
                Assert.Equal(2, store.RunClaimCount);
            }
        }
        finally
        {
            orchestrator.Release.TrySetResult();
            await manager.StopAsync(CancellationToken.None);
        }
        Assert.NotNull(manager.ExecuteTask);
        Assert.True(manager.ExecuteTask.IsCompleted);
        Assert.False(manager.ExecuteTask.IsFaulted, manager.ExecuteTask.Exception?.ToString());
        Assert.Same(parent, Activity.Current);
        Assert.Equal(journaled ? 1 : 2, orchestrator.CallCount);
        Assert.Equal(0, workspaces.DeleteCalls);
        Assert.Equal(0, workspaces.ArchiveCalls);
        probe.AssertObserved(jobId, expectedStatus, orchestrator, journaled);
        using var reloaded = CreateManager(services, store, "run-trace-reload",
            actionJournalOptions: journaled ? new AgentActionJournalOptions { Provider = "SqlServer" } : null,
            actionJournalRepository: journal);
        Assert.Equal(expectedStatus, (await reloaded.GetAsync(jobId, CancellationToken.None))?.Status);
        if (nextId is not null)
            Assert.Equal(AgentJobStatus.Succeeded, (await reloaded.GetAsync(nextId.Value, CancellationToken.None))?.Status);
        if (manualRecovery)
            Assert.Contains("ManualRecovery", (await Assert.ThrowsAsync<InvalidOperationException>(
                () => reloaded.RetryAsync(jobId, CancellationToken.None))).Message);
        Assert.Equal(journaled ? 1 : 2, orchestrator.CallCount);
    }

    private sealed class RunTraceOrchestrator(string outcome, Exception failure) : IAgentOrchestrator
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<Activity?> BeforeAwait { get; } = new();
        public ConcurrentQueue<Activity?> AfterAwait { get; } = new();
        public AgentRunExecutionContext? Context { get; private set; }
        public CancellationToken BusinessCancellation { get; private set; }
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken token) => ExecuteAsync(null, token);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, IAgentRunProgressReporter reporter, CancellationToken token) =>
            ExecuteAsync(null, token);
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, AgentRunExecutionContext context,
            IAgentRunProgressReporter reporter, CancellationToken token) => ExecuteAsync(context, token);
        private async Task<AgentRunResult> ExecuteAsync(AgentRunExecutionContext? context, CancellationToken token)
        {
            var call = Interlocked.Increment(ref _calls);
            BeforeAwait.Enqueue(Activity.Current);
            if (call == 1)
            {
                Context = context;
                BusinessCancellation = token;
                Entered.TrySetResult();
                await Release.Task;
            }
            else await Task.Yield();
            AfterAwait.Enqueue(Activity.Current);
            if (call == 1)
            {
                if (outcome == "cancel") token.ThrowIfCancellationRequested();
                if (outcome is "failure" or "manual" or "source-revision-exhausted" or "source-journal-transient")
                    throw failure;
            }
            return new AgentRunResult
            {
                RunId = context?.RunId ?? Guid.NewGuid(),
                Status = AgentRunStatus.Succeeded,
                CompletedAt = DateTimeOffset.UtcNow
            };
        }
    }

    private sealed class RunTraceProbe : ILogger<AgentJobManager>, IDisposable
    {
        private const string Operation = "agent.job.run";
        private readonly string _boundary;
        private readonly Activity _parent;
        private readonly Exception _fault;
        private readonly ActivityListener _trace;
        private readonly MeterListener _meter;
        private readonly ConcurrentQueue<string> _timeline = new();
        private readonly ConcurrentQueue<string> _faults = new();
        private readonly ConcurrentQueue<(ActivityContext Parent, ActivityKind Kind, Activity? Current)> _samples = new();
        private readonly ConcurrentQueue<(Activity? Previous, Activity? Current)> _changes = new();
        private readonly ConcurrentQueue<(Activity Span, Activity? Current)> _starts = new();
        private readonly ConcurrentQueue<(Activity Span, Activity? Current, KeyValuePair<string, object?>[] Tags,
            ActivityStatusCode Status, string? Description)> _stops = new();
        public ConcurrentQueue<(double Value, KeyValuePair<string, object?>[] Tags)> Completions { get; } = new();
        public ConcurrentQueue<Exception?> Errors { get; } = new();
        public RunTraceProbe(string boundary, string fault, Activity parent)
        {
            _boundary = boundary; _parent = parent;
            _fault = fault == "oce" ? new OperationCanceledException("Injected trace cancellation.", new CancellationToken(true))
                : new IOException("Injected trace callback failure.");
            _trace = new ActivityListener
            {
                ShouldListenTo = source => ReferenceEquals(source, AgentDiagnostics.ActivitySource),
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    if (options.Name != Operation) return ActivitySamplingResult.None;
                    _samples.Enqueue((options.Parent, options.Kind, Activity.Current));
                    Observe("sample");
                    return boundary == "none" ? ActivitySamplingResult.None : ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = activity =>
                {
                    if (activity.OperationName != Operation) return;
                    _starts.Enqueue((activity, Activity.Current));
                    Observe("started");
                },
                ActivityStopped = activity =>
                {
                    if (activity.OperationName != Operation) return;
                    _stops.Enqueue((activity, Activity.Current, activity.TagObjects.ToArray(), activity.Status, activity.StatusDescription));
                    Observe("stopped");
                }
            };
            _meter = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, AgentDiagnostics.Meter) && instrument.Name == AgentDiagnostics.JobRunDurationMetricName) listener.EnableMeasurementEvents(instrument);
                }
            };
            _meter.SetMeasurementEventCallback<double>((_, value, tags, _) => Completions.Enqueue((value, tags.ToArray())));
            _meter.Start();
            Activity.CurrentChanged += CurrentChanged;
            if (boundary != "no-listener") ActivitySource.AddActivityListener(_trace);
        }
        private bool FailsAt(string boundary) => _boundary == boundary ||
            (_boundary == "start-stop" && boundary is "started" or "stopped") ||
            (_boundary == "stop-exit" && boundary is "stopped" or "current-exit");
        private void Observe(string boundary)
        {
            _timeline.Enqueue(boundary);
            if (!FailsAt(boundary)) return;
            _faults.Enqueue(boundary);
            throw _fault;
        }
        private void CurrentChanged(object? sender, ActivityChangedEventArgs args)
        {
            if (args.Current?.OperationName == Operation && ReferenceEquals(args.Current.Source, AgentDiagnostics.ActivitySource))
            {
                _changes.Enqueue((args.Previous, args.Current)); Observe("current-enter");
            }
            else if (args.Previous?.OperationName == Operation && ReferenceEquals(args.Previous.Source, AgentDiagnostics.ActivitySource))
            {
                _changes.Enqueue((args.Previous, args.Current)); Observe("current-exit");
            }
        }
        public void AssertObserved(Guid jobId, AgentJobStatus status, RunTraceOrchestrator orchestrator, bool journaled)
        {
            var runs = journaled ? 1 : 2;
            var active = _boundary is not ("sample" or "current-enter" or "started" or "start-stop" or "none" or "no-listener");
            var allocated = _boundary is not ("sample" or "none" or "no-listener");
            var expected = new List<string>();
            if (_boundary != "no-listener") expected.Add("sample");
            if (allocated)
            {
                expected.Add("current-enter");
                if (!FailsAt("current-enter")) expected.Add("started");
                expected.AddRange(["stopped", "current-exit"]);
            }
            Assert.Equal(Enumerable.Range(0, runs).SelectMany(_ => expected), _timeline);
            Assert.Equal(Enumerable.Range(0, runs).SelectMany(_ => expected.Where(FailsAt)), _faults);
            Assert.Equal(_boundary == "no-listener" ? 0 : runs, _samples.Count);
            foreach (var sample in _samples)
            {
                Assert.Equal(_parent.Context, sample.Parent); Assert.Equal(ActivityKind.Internal, sample.Kind);
                Assert.Same(_parent, sample.Current);
            }
            var changes = _changes.ToArray();
            Assert.Equal(allocated ? 2 * runs : 0, changes.Length);
            for (var i = 0; i < changes.Length; i += 2)
            {
                Assert.Same(_parent, changes[i].Previous);
                Assert.Same(changes[i].Current, changes[i + 1].Previous);
                Assert.Same(_parent, changes[i + 1].Current);
                Assert.True(changes[i].Current?.IsStopped);
            }
            foreach (var start in _starts) Assert.Same(start.Span, start.Current);
            var stops = _stops.ToArray();
            Assert.Equal(allocated ? runs : 0, stops.Length);
            for (var i = 0; i < stops.Length; i++)
            {
                var stop = stops[i];
                Assert.Same(stop.Span, stop.Current);
                Assert.Equal(_parent.SpanId, stop.Span.ParentSpanId);
                if (!active)
                {
                    Assert.Empty(stop.Tags); Assert.Equal(ActivityStatusCode.Unset, stop.Status); continue;
                }
                var tags = stop.Tags.ToDictionary(p => p.Key, p => p.Value);
                var expectedStatus = i == 0 ? status : AgentJobStatus.Succeeded;
                Assert.Equal(i == 0 && journaled ? 8 : 5, tags.Count);
                if (i == 0) Assert.Equal(jobId, tags["agent.job.id"]);
                Assert.Equal(1, tags["agent.job.attempt"]);
                var worker = Assert.IsType<string>(tags["agent.worker.id"]);
                Assert.StartsWith("run-trace-node:", worker);
                Assert.EndsWith("/worker-1", worker);
                if (i > 0) Assert.Equal(stops[0].Tags.Single(t => t.Key == "agent.worker.id").Value, worker);
                Assert.Equal(true, tags["agent.lease.enabled"]);
                Assert.Equal(expectedStatus.ToString(), tags["agent.job.status"]);
                Assert.Equal(expectedStatus == AgentJobStatus.Failed ? ActivityStatusCode.Error : ActivityStatusCode.Ok, stop.Status);
                Assert.Null(stop.Description);
                if (i == 0 && journaled)
                {
                    Assert.Equal(orchestrator.Context!.RunId, tags["agent.run.id"]);
                    Assert.Equal(orchestrator.Context.RunAttemptId, tags["agent.run_attempt.id"]);
                    Assert.Equal(false, tags["agent.cancellation.deferred_to_source_integration"]);
                }
            }
            var before = orchestrator.BeforeAwait.ToArray();
            var after = orchestrator.AfterAwait.ToArray();
            Assert.Equal(runs, before.Length); Assert.Equal(runs, after.Length);
            for (var i = 0; i < runs; i++)
            {
                Assert.Same(active ? stops[i].Span : _parent, before[i]);
                Assert.Same(before[i], after[i]);
            }
            Assert.Equal(runs, Completions.Count);
            foreach (var completion in Completions)
            {
                Assert.True(double.IsFinite(completion.Value) && completion.Value >= 0);
                Assert.DoesNotContain(completion.Tags, t => t.Key.Contains("id", StringComparison.Ordinal));
            }
        }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Error && formatter(state, error).StartsWith("Background agent job ", StringComparison.Ordinal))
                Errors.Enqueue(error);
        }
        public void Dispose()
        {
            Activity.CurrentChanged -= CurrentChanged;
            _trace.Dispose(); _meter.Dispose();
        }
    }
}
