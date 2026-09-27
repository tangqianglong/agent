using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(JobRunCompletionTelemetryCollection.Name)]
public sealed class JobRunCompletionTelemetryTests
{
    [Fact]
    public async Task QueueWaitTelemetry_HostileObserverCannotLeakAdmissionWhenClaimNoLongerRunnable()
    {
        var snapshot = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Cancelled,
            RunStatus = AgentRunStatus.Cancelled
        }, []);
        var store = new TelemetryStore();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { MaxQueueDepth = 1 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var state = CreateManagedLeasedState(manager, snapshot);
        using var deadlineCleanup = new ManagedLeaseDeadlineCleanup(state);
        var admission = GetAdmissionSlots(manager);
        Assert.True(admission.Wait(0));
        SetIntField(state, "SlotHeld", 1);

        var observations = 0;
        bool? observedLease = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.QueueWaitDurationMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name != AgentDiagnostics.QueueWaitDurationMetricName)
                return;

            Assert.Equal(1, tags.Length);
            Assert.Equal("lease", tags[0].Key);
            observedLease = Assert.IsType<bool>(tags[0].Value);
            Interlocked.Increment(ref observations);
            throw new InvalidOperationException("simulated hostile queue-wait observer");
        });
        listener.Start();

        await InvokeManagedExecutionAsync(manager, state);

        Assert.Equal(1, Volatile.Read(ref observations));
        Assert.True(observedLease);
        Assert.Equal(0, GetIntField(state, "SlotHeld"));
        Assert.Equal(1, admission.CurrentCount);
        Assert.True(admission.Wait(0));
        admission.Release();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-0.001)]
    public void QueueWaitWrapper_RejectsInvalidElapsedValuesWithoutPublishing(double elapsedMilliseconds)
    {
        var observations = 0;
        using var listener = CreateQueueWaitCountingListener(() => Interlocked.Increment(ref observations));

        Assert.False(AgentDiagnostics.TryRecordQueueWait(elapsedMilliseconds, hasLease: true));
        Assert.Equal(0, Volatile.Read(ref observations));
    }

    [Fact]
    public void TerminalSettlement_HostileObserversCannotLeakAdmissionCapacityOrSuppressSiblingMetric()
    {
        var snapshot = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Failed,
            RunStatus = AgentRunStatus.Failed
        }, []);
        var store = new TelemetryStore();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions { MaxQueueDepth = 1 },
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var state = CreateManagedLeasedState(manager, snapshot);
        using var deadlineCleanup = new ManagedLeaseDeadlineCleanup(state);
        var admission = GetAdmissionSlots(manager);
        Assert.True(admission.Wait(0));
        SetIntField(state, "SlotHeld", 1);

        var durationObservations = 0;
        var completionObservations = 0;
        string? durationStatus = null;
        string? completionStatus = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is AgentDiagnostics.JobRunDurationMetricName or
                    AgentDiagnostics.JobRunsCompletedMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name != AgentDiagnostics.JobRunDurationMetricName)
                return;

            Assert.Equal(1, tags.Length);
            durationStatus = Assert.IsType<string>(tags[0].Value);
            Interlocked.Increment(ref durationObservations);
            throw new InvalidOperationException("simulated hostile duration observer");
        });
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (instrument.Name != AgentDiagnostics.JobRunsCompletedMetricName)
                return;

            Assert.Equal(1, tags.Length);
            completionStatus = Assert.IsType<string>(tags[0].Value);
            Interlocked.Increment(ref completionObservations);
            throw new InvalidOperationException("simulated hostile completion observer");
        });
        listener.Start();

        InvokeTerminalSettlement(manager, state);

        Assert.Equal(1, Volatile.Read(ref durationObservations));
        Assert.Equal(1, Volatile.Read(ref completionObservations));
        Assert.Equal("Failed", durationStatus);
        Assert.Equal("Failed", completionStatus);
        Assert.Equal(0, GetIntField(state, "SlotHeld"));
        Assert.Equal(1, admission.CurrentCount);
        Assert.True(admission.Wait(0));
        admission.Release();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-0.001)]
    public void CompletionWrapper_RejectsInvalidElapsedValuesWithoutPublishing(double elapsedMilliseconds)
    {
        var observations = 0;
        using var listener = CreateCountingListener(() => Interlocked.Increment(ref observations));

        Assert.False(AgentDiagnostics.TryRecordJobRunCompletion(AgentJobStatus.Succeeded, elapsedMilliseconds));
        Assert.Equal(0, Volatile.Read(ref observations));
    }

    [Fact]
    public void CompletionWrapper_RejectsUnknownStatusWithoutPublishing()
    {
        var observations = 0;
        using var listener = CreateCountingListener(() => Interlocked.Increment(ref observations));

        Assert.False(AgentDiagnostics.TryRecordJobRunCompletion((AgentJobStatus)int.MaxValue, 1));
        Assert.Equal(0, Volatile.Read(ref observations));
    }

    [Fact]
    public void ManagedLeaseFixture_UsesMonotonicStartAndDisposesItsUncachedDeadline()
    {
        var snapshot = new AgentJobSnapshot(new AgentRunJob
        {
            Status = AgentJobStatus.Running,
            RunStatus = AgentRunStatus.Developing
        }, []);
        using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = new AgentJobManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            new TelemetryStore(),
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions(),
            workerExecutionAdmissionGate: TestAdmissionGates.OpenWorker,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission);
        var before = TimeProvider.System.GetTimestamp();
        var state = CreateManagedLeasedState(manager, snapshot);
        using var deadlineCleanup = new ManagedLeaseDeadlineCleanup(state);
        var after = TimeProvider.System.GetTimestamp();
        var lease = state.GetType().GetProperty("Lease")!.GetValue(state);
        Assert.NotNull(lease);
        Assert.Same(lease, state.GetType().GetProperty("LeaseDeadline")!.GetValue(state));
        Assert.True(Assert.IsType<bool>(state.GetType().GetField("RequiresFencedPersistence")!.GetValue(state)));
        Assert.Equal(0, GetIntField(state, "LeaseLost"));
        var started = Assert.IsType<long>(lease.GetType()
            .GetField("_deadlineStarted", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(lease));
        Assert.InRange(started, before, after);
        var timer = lease.GetType().GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(timer.GetValue(lease));

        // These isolated states are not cached in the manager; the fixture must own its timer.
        // Verify cleanup even though AgentJobManager.Dispose cannot discover the uncached state.
        deadlineCleanup.Dispose();
        Assert.Null(timer.GetValue(lease));
        Assert.True(Assert.IsType<bool>(lease.GetType()
            .GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lease)));
        deadlineCleanup.Dispose();
        Assert.Null(timer.GetValue(lease));
    }

    private static MeterListener CreateQueueWaitCountingListener(Action observed)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.QueueWaitDurationMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => observed());
        listener.Start();
        return listener;
    }

    private static MeterListener CreateCountingListener(Action observed)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is AgentDiagnostics.JobRunDurationMetricName or
                    AgentDiagnostics.JobRunsCompletedMetricName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => observed());
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => observed());
        listener.Start();
        return listener;
    }

    private static object CreateManagedLeasedState(AgentJobManager manager, AgentJobSnapshot snapshot)
    {
        // These managers use TimeProvider.System; lease age must use that same monotonic clock.
        var leaseStarted = TimeProvider.System.GetTimestamp();
        var lease = new AgentJobLease(
            snapshot,
            "telemetry-test-worker",
            17,
            DateTimeOffset.UtcNow.AddMinutes(1),
            CancellationRequested: false);
        return typeof(AgentJobManager)
            .GetMethod("CreateManagedJob", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [lease, leaseStarted])!;
    }

    private static async Task InvokeManagedExecutionAsync(AgentJobManager manager, object state)
    {
        var invocation = typeof(AgentJobManager)
            .GetMethod("ExecuteManagedJobAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [state, "queue-wait-test-worker", CancellationToken.None]);
        await Assert.IsAssignableFrom<Task>(invocation);
    }

    private static void InvokeTerminalSettlement(AgentJobManager manager, object state)
    {
        typeof(AgentJobManager)
            .GetMethod("CompleteJobRunAndReleaseAdmission", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [state, Stopwatch.GetTimestamp(), null]);
    }

    private static SemaphoreSlim GetAdmissionSlots(AgentJobManager manager) =>
        (SemaphoreSlim)typeof(AgentJobManager)
            .GetField("_admissionSlots", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;

    private static int GetIntField(object state, string name) =>
        (int)state.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public)!.GetValue(state)!;

    private static void SetIntField(object state, string name, int value) =>
        state.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public)!.SetValue(state, value);

    private sealed class ManagedLeaseDeadlineCleanup(object state) : IDisposable
    {
        public void Dispose() => state.GetType()
            .GetMethod("DisposeLeaseDeadline", BindingFlags.Instance | BindingFlags.Public)!
            .Invoke(state, [true]);
    }

    private sealed class TelemetryStore : IAgentJobStore
    {
        public bool SupportsDistributedLeases => true;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}

