using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class AgentJobStartupDiagnosticIsolationTests
{
    private const string Operation = "agent.job_store.startup_projection";
    private const string Template = "Loaded {JobCount} startup job snapshots with {EventCount} recent events in {ElapsedMilliseconds:F1} ms";
    private static readonly string[] Scenarios =
    [
        "owned", "empty", "owned-cancelled", "load-io", "load-denied", "load-oce", "load-cancelled", "load-io-cancelled",
        "enumeration-io", "enumeration-oce", "enumeration-cancelled", "hydration-io", "hydration-oce", "hydration-cancelled"
    ];

    [Fact]
    public Task SentinelMetricFailureCannotAbortSuccessfulStartup() => AssertStartupAsync("owned", "duration", "io");
    [Fact]
    public Task SentinelErrorCounterCannotMaskStorageDenial() => AssertStartupAsync("load-denied", "errors", "io");
    [Fact]
    public Task SentinelActivityStartCannotPreventStorageRead() => AssertStartupAsync("owned", "started", "io");
    [Fact]
    public Task SentinelActivityStopCannotTurnStartupIntoFailure() => AssertStartupAsync("owned", "stopped", "io");

    public static IEnumerable<object[]> HealthyCases() => Scenarios.Concat(["initialize-io", "initialize-cancelled"])
        .Select(s => new object[] { s });
    [Theory]
    [MemberData(nameof(HealthyCases))]
    public Task HealthyPreservesStartupAuthority(string scenario) => AssertStartupAsync(scenario, "none", "none");

    public static IEnumerable<object[]> FaultCases()
    {
        foreach (var scenario in Scenarios)
        foreach (var boundary in new[] { "sample", "current-enter", "started", "stopped", "current-exit" }
            .Concat(DiagnosticBoundaries(Outcome(scenario))).Concat(["completion-all", "start-stop"]))
        foreach (var fault in new[] { "io", "oce" })
            yield return [scenario, boundary, fault];
    }
    [Theory]
    [MemberData(nameof(FaultCases))]
    public Task PublicStartupIsIndependentOfDiagnosticFailures(string scenario, string boundary, string fault) =>
        AssertStartupAsync(scenario, boundary, fault);

    private static string Outcome(string scenario) => scenario switch
    {
        "load-cancelled" or "enumeration-cancelled" => "cancelled",
        "owned" or "empty" or "owned-cancelled" or "hydration-io" or "hydration-oce" or "hydration-cancelled" => "success",
        _ => "error"
    };
    private static string[] DiagnosticBoundaries(string outcome) => outcome switch
    {
        "success" => ["duration", "jobs", "events", "log"],
        "cancelled" => ["duration"],
        _ => ["duration", "errors"]
    };

    private static async Task AssertStartupAsync(string scenario, string boundary, string fault)
    {
        using var parent = new Activity("startup-test-parent").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var caller = new CancellationTokenSource();
        Exception? authoritative = scenario is "owned" or "empty" or "owned-cancelled" ? null
            : scenario == "load-denied" ? new UnauthorizedAccessException("Authoritative projection denial.")
            : scenario.EndsWith("-io", StringComparison.Ordinal) || scenario == "load-io-cancelled"
                ? new IOException("Authoritative startup storage/materialization failure.")
                : new OperationCanceledException("Authoritative startup cancellation.", caller.Token);
        var store = new ControlledStartupStore(scenario, authoritative);
        using var probe = new StartupProbe(boundary, fault, parent);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(services.GetRequiredService<IServiceScopeFactory>(), store,
            probe, new AgentJobOptions { MaxEventsPerJob = 3 }, DisabledWorkerExecutionAdmissionGate.Instance,
            TestAdmissionGates.OpenSubmission, hostOptions: new AgentHostOptions { Role = AgentHostRole.Api });
        var startup = Record.ExceptionAsync(() => manager.StartAsync(caller.Token));
        try
        {
            await Task.WhenAny(store.Entered.Task, startup).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(store.Entered.Task.IsCompleted, "Diagnostic callback aborted startup before the authoritative store operation.");
            Assert.False(startup.IsCompleted);
            Assert.Empty(probe.Measurements);
            Assert.Empty(probe.StartupLogs);
            var initialFailure = scenario.StartsWith("initialize-", StringComparison.Ordinal);
            Assert.Same(initialFailure || probe.FailsAt("sample") || probe.FailsAt("current-enter") || probe.FailsAt("started")
                ? parent : probe.ObservedActivity, store.CurrentAtRead);
            if (scenario.EndsWith("-cancelled", StringComparison.Ordinal)) caller.Cancel();
            store.Release.TrySetResult();
            var observed = await startup.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(authoritative, observed);
            if (observed is OperationCanceledException cancelled) Assert.Equal(caller.Token, cancelled.CancellationToken);
            Assert.Same(parent, Activity.Current);
            Assert.Equal(1, store.InitializeCalls);
            Assert.Equal(initialFailure ? 0 : 1, store.LoadCalls);
            Assert.Equal(caller.Token, store.InitializeToken);
            if (!initialFailure) Assert.Equal(caller.Token, store.LoadToken);
            Assert.Equal(0, store.UnexpectedCalls);
            Assert.Equal(scenario.EndsWith("-cancelled", StringComparison.Ordinal), caller.IsCancellationRequested);
            if (authoritative is null)
            {
                Assert.NotNull(manager.ExecuteTask);
                if (scenario == "owned-cancelled")
                {
                    // .NET 10 StartAsync succeeds even when its newly scheduled ExecuteTask is cancelled.
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => manager.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10)));
                    Assert.True(manager.ExecuteTask.IsCanceled);
                }
                else
                {
                    await manager.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(manager.ExecuteTask.IsCompletedSuccessfully);
                }
                Assert.Equal(scenario == "empty" ? 0 : 1, CachedJobCount(manager));
                Assert.Equal(AgentJobStatus.Running, store.Snapshot.Job.Status);
                Assert.Equal(AgentRunStatus.Planning, store.Snapshot.Job.RunStatus);
                Assert.Equal("preserved-startup-state", store.Snapshot.Job.CurrentMessage);
                Assert.Equal([5L, 7L], store.Snapshot.Events.Select(e => e.Sequence));
            }
            else
            {
                Assert.Null(manager.ExecuteTask);
                Assert.Equal(scenario.StartsWith("hydration-", StringComparison.Ordinal) ? 1 : 0, CachedJobCount(manager));
            }
            if (store.FaultingSnapshots is { } snapshots)
            {
                Assert.Equal(scenario.StartsWith("hydration-", StringComparison.Ordinal) ? 2 : 1, snapshots.Enumerations);
                Assert.Equal(1, snapshots.Faults);
            }
            probe.AssertObserved(initialFailure, Outcome(scenario), scenario == "empty" ? 0 : 1,
                scenario == "empty" ? 0 : 2, authoritative?.GetType().Name);
        }
        finally
        {
            store.Release.TrySetResult();
            await startup.WaitAsync(TimeSpan.FromSeconds(10));
            await manager.StopAsync(CancellationToken.None);
        }
    }

    private static int CachedJobCount(AgentJobManager manager)
    {
        var jobs = typeof(AgentJobManager).GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        return (int)jobs.GetType().GetProperty("Count")!.GetValue(jobs)!;
    }

    private sealed class ControlledStartupStore : IAgentJobStore
    {
        private readonly string _scenario;
        private readonly Exception? _error;
        public ControlledStartupStore(string scenario, Exception? error)
        {
            _scenario = scenario;
            _error = error;
            var job = new AgentRunJob { Status = AgentJobStatus.Running, RunStatus = AgentRunStatus.Planning,
                CurrentMessage = "preserved-startup-state", LastEventSequence = 7 };
            Snapshot = new AgentJobSnapshot(job, new long[] { 5, 7 }.Select(n => new AgentJobEvent
            {
                JobId = job.JobId, Sequence = n, Progress = new AgentRunProgress { EventType = "safe-startup", Message = "preserved-event" }
            }).ToList()) { Owner = new AgentResourceOwner(new string('a', 64), new string('b', 64)) };
        }
        public bool SupportsDistributedLeases => true;
        public AgentJobSnapshot Snapshot { get; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int InitializeCalls { get; private set; }
        public int LoadCalls { get; private set; }
        public int UnexpectedCalls { get; private set; }
        public CancellationToken InitializeToken { get; private set; }
        public CancellationToken LoadToken { get; private set; }
        public Activity? CurrentAtRead { get; private set; }
        public ThrowingSnapshots? FaultingSnapshots { get; private set; }
        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            InitializeCalls++;
            InitializeToken = cancellationToken;
            if (!_scenario.StartsWith("initialize-", StringComparison.Ordinal)) return;
            CurrentAtRead = Activity.Current;
            Entered.TrySetResult();
            await Release.Task;
            throw _error!;
        }
        public async Task<IReadOnlyList<AgentJobSnapshot>> LoadStartupAsync(CancellationToken cancellationToken)
        {
            LoadCalls++;
            LoadToken = cancellationToken;
            CurrentAtRead = Activity.Current;
            Entered.TrySetResult();
            await Release.Task;
            if (_scenario.StartsWith("load-", StringComparison.Ordinal)) throw _error!;
            if (_scenario == "empty") return [];
            if (_error is not null)
                return FaultingSnapshots = new ThrowingSnapshots(Snapshot, _error, _scenario.StartsWith("hydration-", StringComparison.Ordinal) ? 2 : 1);
            return [Snapshot];
        }
        private Exception Unexpected() { UnexpectedCalls++; return new InvalidOperationException("Unexpected startup fallback/write/claim."); }
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) => throw Unexpected();
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) => throw Unexpected();
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid id, CancellationToken cancellationToken) => throw Unexpected();
        public Task<AgentJobLease?> TryClaimNextAsync(string owner, TimeSpan duration, CancellationToken token) => throw Unexpected();
    }
    private sealed class ThrowingSnapshots(AgentJobSnapshot snapshot, Exception error, int failOnEnumeration) : IReadOnlyList<AgentJobSnapshot>
    {
        public int Enumerations { get; private set; }
        public int Faults { get; private set; }
        public int Count => 1;
        public AgentJobSnapshot this[int index] => index == 0 ? snapshot : throw new IndexOutOfRangeException();
        public IEnumerator<AgentJobSnapshot> GetEnumerator()
        {
            Enumerations++;
            yield return snapshot;
            if (Enumerations == failOnEnumeration) { Faults++; throw error; }
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class StartupProbe : ILogger<AgentJobManager>, IDisposable
    {
        private readonly string _boundary;
        private readonly string _fault;
        private readonly Activity _parent;
        private readonly MeterListener _meter;
        private readonly ActivityListener _trace;
        private readonly ConcurrentQueue<string> _timeline = new();
        private readonly ConcurrentQueue<string> _faults = new();
        private KeyValuePair<string, object?>[]? _stoppedTags;
        private ActivityStatusCode _stoppedStatus;
        private string? _stoppedDescription;
        private int _restoredParent;
        public Activity? ObservedActivity { get; private set; }
        public ConcurrentQueue<(string Boundary, double Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = new();
        public ConcurrentQueue<KeyValuePair<string, object?>[]> StartupLogs { get; } = new();
        public StartupProbe(string boundary, string fault, Activity parent)
        {
            _boundary = boundary;
            _fault = fault;
            _parent = parent;
            var instruments = new Dictionary<Instrument, string>
            {
                [AgentDiagnostics.JobStoreStartupProjectionMilliseconds] = "duration",
                [AgentDiagnostics.JobStoreStartupProjectionJobs] = "jobs",
                [AgentDiagnostics.JobStoreStartupProjectionEvents] = "events",
                [AgentDiagnostics.JobStoreStartupProjectionErrors] = "errors"
            };
            _meter = new MeterListener { InstrumentPublished = (i, listener) => { if (instruments.ContainsKey(i)) listener.EnableMeasurementEvents(i); } };
            void Measure(Instrument i, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var name = instruments[i];
                Measurements.Enqueue((name, value, tags.ToArray()));
                Observe(name);
            }
            _meter.SetMeasurementEventCallback<long>((i, value, tags, _) => Measure(i, value, tags));
            _meter.SetMeasurementEventCallback<double>((i, value, tags, _) => Measure(i, value, tags));
            _meter.Start();
            _trace = new ActivityListener
            {
                ShouldListenTo = source => ReferenceEquals(source, AgentDiagnostics.ActivitySource),
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    if (options.Name != Operation) return ActivitySamplingResult.None;
                    Assert.Equal(_parent.Context, options.Parent);
                    Assert.Equal(ActivityKind.Internal, options.Kind);
                    Observe("sample");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = activity =>
                {
                    if (activity.OperationName != Operation) return;
                    ObservedActivity = activity;
                    Assert.Same(activity, Activity.Current);
                    Observe("started");
                },
                ActivityStopped = activity =>
                {
                    if (activity.OperationName != Operation) return;
                    _stoppedTags = activity.TagObjects.ToArray();
                    _stoppedStatus = activity.Status;
                    _stoppedDescription = activity.StatusDescription;
                    Observe("stopped");
                }
            };
            Activity.CurrentChanged += CurrentChanged;
            ActivitySource.AddActivityListener(_trace);
        }
        private void CurrentChanged(object? sender, ActivityChangedEventArgs args)
        {
            if (args.Current?.OperationName == Operation && ReferenceEquals(args.Current.Source, AgentDiagnostics.ActivitySource))
            {
                ObservedActivity = args.Current;
                Observe("current-enter");
            }
            else if (args.Previous?.OperationName == Operation && ReferenceEquals(args.Previous.Source, AgentDiagnostics.ActivitySource))
            {
                Assert.Same(_parent, args.Current);
                Interlocked.Increment(ref _restoredParent);
                Observe("current-exit");
            }
        }
        public bool FailsAt(string boundary) => _boundary == boundary
            || (_boundary == "start-stop" && boundary is "started" or "stopped")
            || (_boundary == "completion-all" && boundary is "duration" or "jobs" or "events" or "errors" or "log" or "stopped" or "current-exit");
        private void Observe(string boundary)
        {
            _timeline.Enqueue(boundary);
            if (!FailsAt(boundary)) return;
            _faults.Enqueue(boundary);
            if (_fault == "oce") throw new OperationCanceledException("Injected startup diagnostic cancellation.", new CancellationToken(true));
            throw new IOException("Injected startup diagnostic failure.");
        }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> fields) return;
            var values = fields.ToArray();
            if (!values.Any(p => p.Key == "{OriginalFormat}" && Equals(p.Value, Template))) return;
            Assert.Equal(LogLevel.Information, level);
            Assert.Null(exception);
            StartupLogs.Enqueue(values);
            Observe("log");
        }
        public void AssertObserved(bool initializeFailure, string outcome, int jobs, int events, string? errorType)
        {
            if (initializeFailure)
            {
                Assert.Empty(_timeline);
                Assert.Empty(Measurements);
                Assert.Empty(StartupLogs);
                Assert.Null(ObservedActivity);
                return;
            }
            var expected = new List<string> { "sample" };
            var active = false;
            if (!FailsAt("sample"))
            {
                expected.Add("current-enter");
                if (!FailsAt("current-enter")) expected.Add("started");
                active = !FailsAt("current-enter") && !FailsAt("started");
                if (!active) expected.AddRange(["stopped", "current-exit"]);
            }
            expected.AddRange(DiagnosticBoundaries(outcome));
            if (active) expected.AddRange(["stopped", "current-exit"]);
            Assert.Equal(expected, _timeline.ToArray());
            Assert.Equal(expected.Where(FailsAt), _faults.ToArray());
            Assert.Equal(FailsAt("sample") ? 0 : 1, _restoredParent);
            var measured = Measurements.ToArray();
            Assert.Equal(DiagnosticBoundaries(outcome).Where(b => b != "log"), measured.Select(m => m.Boundary));
            foreach (var m in measured)
            {
                var tag = Assert.Single(m.Tags);
                Assert.Equal("outcome", tag.Key);
                Assert.Equal(outcome, Assert.IsType<string>(tag.Value));
                if (m.Boundary == "duration") Assert.True(double.IsFinite(m.Value) && m.Value >= 0);
                else Assert.Equal(m.Boundary == "jobs" ? jobs : m.Boundary == "events" ? events : 1, m.Value);
            }
            if (outcome == "success")
            {
                var log = Assert.Single(StartupLogs);
                Assert.Equal(["JobCount", "EventCount", "ElapsedMilliseconds", "{OriginalFormat}"], log.Select(x => x.Key));
                Assert.Equal(jobs, Assert.IsType<int>(log[0].Value));
                Assert.Equal(events, Assert.IsType<long>(log[1].Value));
                Assert.Equal(measured[0].Value, Assert.IsType<double>(log[2].Value));
            }
            else Assert.Empty(StartupLogs);
            if (!active) return;
            Assert.NotNull(ObservedActivity);
            Assert.True(ObservedActivity.IsStopped);
            Assert.Equal(_parent.Id, ObservedActivity.ParentId);
            Assert.NotNull(_stoppedTags);
            var tags = _stoppedTags.ToDictionary(p => p.Key, p => p.Value);
            Assert.Equal(3, Assert.IsType<int>(tags["agent.job_store.max_events_per_job"]));
            if (outcome == "success")
            {
                Assert.Equal(3, tags.Count);
                Assert.Equal(jobs, Assert.IsType<int>(tags["agent.job_store.job_count"]));
                Assert.Equal(events, Assert.IsType<long>(tags["agent.job_store.event_count"]));
                Assert.Equal(ActivityStatusCode.Ok, _stoppedStatus);
                Assert.Null(_stoppedDescription);
            }
            else
            {
                Assert.Equal(2, tags.Count);
                Assert.Equal(outcome == "cancelled" ? "cancelled" : errorType, tags[outcome == "cancelled" ? "outcome" : "error.type"]);
                Assert.Equal(outcome == "cancelled" ? ActivityStatusCode.Unset : ActivityStatusCode.Error, _stoppedStatus);
                Assert.Equal(outcome == "cancelled" ? null : "startup_projection_failed", _stoppedDescription);
            }
        }
        public void Dispose()
        {
            Activity.CurrentChanged -= CurrentChanged;
            _trace.Dispose();
            _meter.Dispose();
        }
    }
}
