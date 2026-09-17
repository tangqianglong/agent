using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class AgentJobEventPageDiagnosticIsolationTests
{
    private static readonly string[] Scenarios =
    [
        "owned", "empty", "foreign", "legacy", "owned-cancelled",
        "store-io", "store-denied", "store-oce", "store-cancelled", "store-io-cancelled",
        "enumeration-io", "enumeration-oce", "enumeration-cancelled"
    ];
    private static readonly AgentResourceOwner Owner = new(new string('a', 64), new string('b', 64));
    private static readonly AgentResourceOwner ForeignOwner = new(new string('a', 64), new string('c', 64));

    [Fact]
    public Task SentinelDurationFailureCannotDiscardSuccessfulPage() =>
        AssertReadAsync("owned", "duration", "io");

    [Fact]
    public Task SentinelErrorMetricCannotReplaceAuthorizationFailure() =>
        AssertReadAsync("store-denied", "errors", "io");

    public static IEnumerable<object[]> HealthyCases() => Scenarios.Select(scenario => new object[] { scenario });

    [Theory]
    [MemberData(nameof(HealthyCases))]
    public Task HealthyPreservesReadResultOrOriginalException(string scenario) =>
        AssertReadAsync(scenario, "none", "none");

    public static IEnumerable<object[]> FaultCases()
    {
        foreach (var scenario in Scenarios)
        {
            string[] boundaries = ExpectedOutcome(scenario) switch
            {
                "success" => ["duration", "size"],
                "cancelled" => ["duration"],
                _ => ["duration", "errors"]
            };
            foreach (var boundary in boundaries)
            foreach (var fault in new[] { "io", "oce" })
                yield return [scenario, boundary, fault];
            foreach (var fault in new[] { "io", "oce" })
                yield return [scenario, "all", fault];
        }
    }

    [Theory]
    [MemberData(nameof(FaultCases))]
    public Task PublicOwnerScopedReadIsIndependentOfMetricObserverFailures(string scenario, string boundary, string fault) =>
        AssertReadAsync(scenario, boundary, fault);

    [Fact]
    public async Task NullOwnerFailsBeforeStoreOrDiagnosticObservation()
    {
        using var caller = new CancellationTokenSource();
        var probe = new PageDiagnosticProbe("all", "io");
        using var listener = probe.Listen();
        var store = new ControlledPageStore("owned", Owner, null);
        var logger = new UnexpectedPageLogger();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, logger);
        var error = await Assert.ThrowsAsync<ArgumentNullException>(() =>
            manager.GetEventsAsync(store.JobId, 4, null!, caller.Token));
        Assert.Equal("owner", error.ParamName);
        Assert.Equal(0, store.PageReads);
        Assert.Equal(0, store.UnexpectedCalls);
        Assert.Empty(probe.Measurements);
        Assert.Empty(probe.Faults);
        Assert.Equal(0, logger.Calls);
    }

    private static async Task AssertReadAsync(string scenario, string boundary, string fault)
    {
        using var caller = new CancellationTokenSource();
        var expectedError = CreateBusinessError(scenario, caller.Token);
        var storedOwner = scenario == "legacy" ? AgentResourceOwner.LocalDevelopment : Owner;
        var requestedOwner = scenario == "foreign" ? ForeignOwner : storedOwner;
        var store = new ControlledPageStore(scenario, storedOwner, expectedError);
        var probe = new PageDiagnosticProbe(boundary, fault);
        using var listener = probe.Listen();
        var logger = new UnexpectedPageLogger();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateManager(services, store, logger);
        IReadOnlyList<AgentJobEvent>? result = null;
        var read = Record.ExceptionAsync(async () =>
        {
            result = scenario == "legacy"
                ? await manager.GetEventsAsync(store.JobId, 4, caller.Token)
                : await manager.GetEventsAsync(store.JobId, 4, requestedOwner, caller.Token);
        });
        try
        {
            await store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(read.IsCompleted);
            Assert.False(store.Release.Task.IsCompleted);
            Assert.Empty(probe.Measurements);
            Assert.Empty(probe.Faults);
            Assert.Equal(0, logger.Calls);
            if (scenario.EndsWith("-cancelled", StringComparison.Ordinal)) caller.Cancel();
            store.Release.TrySetResult();
            var observed = await read.WaitAsync(TimeSpan.FromSeconds(10));
            if (expectedError is null)
            {
                Assert.Null(observed);
                Assert.NotNull(result);
                if (scenario is "empty" or "foreign")
                {
                    Assert.Empty(result);
                }
                else
                {
                    Assert.Equal([5L, 7L], result.Select(item => item.Sequence));
                    foreach (var item in result)
                    {
                        var original = Assert.Single(store.StoredEvents, source => source.Sequence == item.Sequence);
                        Assert.NotSame(original, item);
                        Assert.NotSame(original.Progress, item.Progress);
                        Assert.Equal(original.JobId, item.JobId);
                        AssertProgress(original.Progress, item.Progress);
                    }
                    result[0].Progress.Message = "consumer-only mutation";
                    result[0].Sequence = 99;
                    Assert.Equal("safe-event-5", store.StoredEvents.Single(item => item.Sequence == 5).Progress.Message);
                    Assert.Equal([7L, 5L, 8L, 4L], store.StoredEvents.Select(item => item.Sequence));
                }
            }
            else
            {
                Assert.Same(expectedError, observed);
                Assert.Null(result);
                if (observed is OperationCanceledException cancelled)
                    Assert.Equal(caller.Token, cancelled.CancellationToken);
            }
            Assert.Equal(scenario.EndsWith("-cancelled", StringComparison.Ordinal), caller.IsCancellationRequested);
            Assert.Equal(1, store.PageReads);
            Assert.Equal(store.JobId, store.LastJobId);
            Assert.Equal(4, store.LastAfterSequence);
            Assert.Equal(2, store.LastMaxCount);
            Assert.Same(requestedOwner, store.LastOwner);
            Assert.Equal(caller.Token, store.LastToken);
            Assert.Equal(0, store.UnexpectedCalls);
            Assert.Equal(0, logger.Calls);
            if (scenario.StartsWith("enumeration-", StringComparison.Ordinal))
            {
                Assert.NotNull(store.FaultingPage);
                Assert.Equal(1, store.FaultingPage.Enumerations);
                Assert.Equal(1, store.FaultingPage.Faults);
            }
            var outcome = ExpectedOutcome(scenario);
            probe.AssertObserved(outcome, scenario is "empty" or "foreign" ? 0 : 2);
        }
        finally
        {
            store.Release.TrySetResult();
            await read.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static string ExpectedOutcome(string scenario) => scenario switch
    {
        "owned" or "empty" or "foreign" or "legacy" or "owned-cancelled" => "success",
        "store-cancelled" or "enumeration-cancelled" => "cancelled",
        _ => "error"
    };

    private static Exception? CreateBusinessError(string scenario, CancellationToken token) => scenario switch
    {
        "store-io" or "store-io-cancelled" or "enumeration-io" => new IOException("Authoritative event read failure."),
        "store-denied" => new UnauthorizedAccessException("Authoritative event access denial."),
        "store-oce" or "store-cancelled" or "enumeration-oce" or "enumeration-cancelled" =>
            new OperationCanceledException("Authoritative event read cancellation.", token),
        _ => null
    };

    private static AgentJobManager CreateManager(ServiceProvider services, IAgentJobStore store, ILogger<AgentJobManager> logger) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), store, logger,
            new AgentJobOptions { EventReadBatchSize = 2 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);

    private static void AssertProgress(AgentRunProgress expected, AgentRunProgress actual)
    {
        Assert.Equal(expected.RunId, actual.RunId);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.EventType, actual.EventType);
        Assert.Equal(expected.Message, actual.Message);
        Assert.Equal(expected.WorkItemId, actual.WorkItemId);
        Assert.Equal(expected.Role, actual.Role);
        Assert.Equal(expected.FailureCode, actual.FailureCode);
        Assert.Equal(expected.RetryAfterSeconds, actual.RetryAfterSeconds);
        Assert.Equal(expected.Attempt, actual.Attempt);
        Assert.Equal(expected.Approved, actual.Approved);
        Assert.Equal(expected.Timestamp, actual.Timestamp);
    }

    private sealed class ControlledPageStore : IAgentJobStore
    {
        private readonly string _scenario;
        private readonly AgentResourceOwner _owner;
        private readonly Exception? _error;
        public ControlledPageStore(string scenario, AgentResourceOwner owner, Exception? error)
        {
            _scenario = scenario;
            _owner = owner;
            _error = error;
            StoredEvents = new long[] { 7, 5, 8, 4 }.Select(sequence => new AgentJobEvent
            {
                JobId = JobId, Sequence = sequence,
                Progress = new AgentRunProgress
                {
                    RunId = Guid.NewGuid(), Status = AgentRunStatus.Planning,
                    EventType = "test.safe-page", Message = $"safe-event-{sequence}",
                    WorkItemId = "work", Role = "developer", FailureCode = "safe-code",
                    RetryAfterSeconds = 3, Attempt = 2, Approved = false,
                    Timestamp = DateTimeOffset.Parse("2026-09-17T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)
                }
            }).ToArray();
        }
        public bool SupportsDistributedLeases => true;
        public Guid JobId { get; } = Guid.NewGuid();
        public AgentJobEvent[] StoredEvents { get; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PageReads { get; private set; }
        public int UnexpectedCalls { get; private set; }
        public Guid LastJobId { get; private set; }
        public long LastAfterSequence { get; private set; }
        public int LastMaxCount { get; private set; }
        public AgentResourceOwner? LastOwner { get; private set; }
        public CancellationToken LastToken { get; private set; }
        public ThrowingPage? FaultingPage { get; private set; }
        private Exception Unexpected()
        {
            UnexpectedCalls++;
            return new InvalidOperationException("Only one owner-scoped bounded event-page read is permitted.");
        }
        public Task InitializeAsync(CancellationToken cancellationToken) => throw Unexpected();
        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) => throw Unexpected();
        public Task<AgentJobSnapshot?> LoadJobAsync(Guid jobId, CancellationToken cancellationToken) => throw Unexpected();
        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) => throw Unexpected();
        public Task<IReadOnlyList<AgentJobEvent>> LoadEventsAsync(Guid jobId, long afterSequence, CancellationToken cancellationToken) => throw Unexpected();
        public Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(Guid jobId, long afterSequence, int maxCount, CancellationToken cancellationToken) => throw Unexpected();
        public async Task<IReadOnlyList<AgentJobEvent>> LoadEventPageAsync(Guid jobId, long afterSequence, int maxCount,
            AgentResourceOwner owner, CancellationToken cancellationToken)
        {
            PageReads++;
            LastJobId = jobId;
            LastAfterSequence = afterSequence;
            LastMaxCount = maxCount;
            LastOwner = owner;
            LastToken = cancellationToken;
            Entered.TrySetResult();
            // The fake releases independently of cancellation to cover both late success and authoritative cancellation.
            await Release.Task;
            if (_error is not null && !_scenario.StartsWith("enumeration-", StringComparison.Ordinal)) throw _error;
            if (owner != _owner || _scenario == "empty") return [];
            var page = StoredEvents.Where(item => item.JobId == jobId && item.Sequence > afterSequence)
                .OrderBy(item => item.Sequence).Take(maxCount).ToArray();
            if (_error is not null)
            {
                FaultingPage = new ThrowingPage(page, _error);
                return FaultingPage;
            }
            return page;
        }
    }

    private sealed class ThrowingPage(AgentJobEvent[] page, Exception error) : IReadOnlyList<AgentJobEvent>
    {
        public int Enumerations { get; private set; }
        public int Faults { get; private set; }
        public int Count => page.Length;
        public AgentJobEvent this[int index] => page[index];
        public IEnumerator<AgentJobEvent> GetEnumerator()
        {
            Enumerations++;
            yield return page[0];
            Faults++;
            throw error;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class UnexpectedPageLogger : ILogger<AgentJobManager>
    {
        public int Calls { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Calls++;
            throw new InvalidOperationException("Unexpected fallback diagnostic.");
        }
    }

    private sealed class PageDiagnosticProbe(string boundary, string fault)
    {
        public ConcurrentQueue<(string Boundary, double Value, KeyValuePair<string, object?>[] Tags)> Measurements { get; } = new();
        public ConcurrentQueue<string> Faults { get; } = new();
        public MeterListener Listen()
        {
            var targets = new Dictionary<Instrument, string>
            {
                [AgentDiagnostics.JobEventPageReadMilliseconds] = "duration",
                [AgentDiagnostics.JobEventPageSize] = "size",
                [AgentDiagnostics.JobEventPageReadErrors] = "errors"
            };
            var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, owner) =>
            {
                if (targets.ContainsKey(instrument)) owner.EnableMeasurementEvents(instrument);
            };
            void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var current = targets[instrument];
                Measurements.Enqueue((current, value, tags.ToArray()));
                if (boundary != "all" && boundary != current) return;
                Faults.Enqueue(current);
                if (fault == "oce") throw new OperationCanceledException("Injected diagnostic cancellation.", new CancellationToken(true));
                throw new IOException("Injected event-page diagnostic failure.");
            }
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            listener.Start();
            return listener;
        }
        public void AssertObserved(string outcome, int size)
        {
            string[] expected = outcome switch
            {
                "success" => ["duration", "size"],
                "cancelled" => ["duration"],
                _ => ["duration", "errors"]
            };
            var measured = Measurements.ToArray();
            Assert.Equal(expected, measured.Select(item => item.Boundary));
            foreach (var item in measured)
            {
                var tag = Assert.Single(item.Tags);
                Assert.Equal("outcome", tag.Key);
                Assert.Equal(outcome, Assert.IsType<string>(tag.Value));
                if (item.Boundary == "duration") Assert.True(double.IsFinite(item.Value) && item.Value >= 0);
                else Assert.Equal(item.Boundary == "size" ? size : 1, item.Value);
            }
            Assert.Equal(expected.Where(current => boundary == "all" || current == boundary), Faults.ToArray());
        }
    }
}
