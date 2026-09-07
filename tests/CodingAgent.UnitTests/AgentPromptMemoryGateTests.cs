using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AgentPromptMemoryGateTests
{
    [Fact]
    public void DefaultAdmissionPolicy_IsFrozenAndBounded()
    {
        var gate = new AgentPromptMemoryGate(10);

        Assert.Equal(AgentOptions.MaximumPromptMemoryWaiters, gate.MaximumWaiters);
        Assert.Equal(
            TimeSpan.FromSeconds(AgentOptions.PromptMemoryAdmissionTimeoutSeconds),
            gate.AdmissionTimeout);
        Assert.Equal(10, gate.CapacityCharacters);
    }

    [Fact]
    public async Task AcquireAsync_BlocksUntilWeightedCapacityIsReleased()
    {
        var gate = CreateGate(10);
        var first = await gate.AcquireAsync(7, CancellationToken.None);
        var secondTask = gate.AcquireAsync(4, CancellationToken.None).AsTask();

        Assert.Equal(7, gate.ReservedCharacters);
        Assert.Equal(4, gate.QueuedCharacters);
        Assert.Equal(1, gate.WaitingCount);
        Assert.False(secondTask.IsCompleted);

        first.Dispose();
        using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(4, gate.ReservedCharacters);
        Assert.Equal(0, gate.QueuedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    [Fact]
    public async Task WeightedFifo_DoesNotLetSmallerTailBypassHead()
    {
        var gate = CreateGate(10);
        var holder = await gate.AcquireAsync(8, CancellationToken.None);
        var headTask = gate.AcquireAsync(7, CancellationToken.None).AsTask();
        var tailTask = gate.AcquireAsync(2, CancellationToken.None).AsTask();

        Assert.False(headTask.IsCompleted);
        Assert.False(tailTask.IsCompleted);
        Assert.Equal(9, gate.QueuedCharacters);

        holder.Dispose();
        using var head = await headTask.WaitAsync(TimeSpan.FromSeconds(1));
        using var tail = await tailTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(9, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    [Fact]
    public async Task AcquireAsync_CanceledHeadWaiterDoesNotBlockFollowers()
    {
        var gate = CreateGate(10);
        using var holder = await gate.AcquireAsync(8, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var canceledTask = gate.AcquireAsync(7, cancellation.Token).AsTask();
        var followerTask = gate.AcquireAsync(2, CancellationToken.None).AsTask();

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledTask);
        using var follower = await followerTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(10, gate.ReservedCharacters);
        Assert.Equal(0, gate.QueuedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    [Fact]
    public async Task CapacityTimeout_RemovesHeadAndDispatchesFollower()
    {
        using var headTimeout = new CancellationTokenSource();
        using var followerTimeout = new CancellationTokenSource();
        var timeouts = new Queue<CancellationTokenSource>([headTimeout, followerTimeout]);
        var gate = new AgentPromptMemoryGate(
            10,
            maximumWaiters: 8,
            admissionTimeout: TimeSpan.FromSeconds(5),
            _ => timeouts.Dequeue());
        using var holder = await gate.AcquireAsync(8, CancellationToken.None);
        var headTask = gate.AcquireAsync(7, CancellationToken.None).AsTask();
        var followerTask = gate.AcquireAsync(2, CancellationToken.None).AsTask();

        headTimeout.Cancel();

        var rejection = await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(() => headTask);
        Assert.Equal(AgentPromptMemoryAdmissionFailure.CapacityTimeout, rejection.Failure);
        using var follower = await followerTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(10, gate.ReservedCharacters);
        Assert.Equal(0, gate.WaitingCount);
    }

    [Fact]
    public async Task Lease_DisposeIsIdempotentAndCannotOverReleaseCapacity()
    {
        var gate = CreateGate(10);
        var first = await gate.AcquireAsync(10, CancellationToken.None);

        first.Dispose();
        first.Dispose();
        using var fullCapacity = await gate.AcquireAsync(10, CancellationToken.None);
        var blockedTask = gate.AcquireAsync(1, CancellationToken.None).AsTask();

        Assert.False(blockedTask.IsCompleted);
        fullCapacity.Dispose();
        using var follower = await blockedTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, gate.ReservedCharacters);
    }

    [Fact]
    public async Task AcquireAsync_RejectsReservationLargerThanProcessCapacity()
    {
        var gate = CreateGate(10);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await gate.AcquireAsync(11, CancellationToken.None));
    }

    [Fact]
    public async Task FullQueue_IsRejectedImmediatelyWithoutChangingCapacity()
    {
        var gate = new AgentPromptMemoryGate(1);
        using var holder = await gate.AcquireAsync(1, CancellationToken.None);
        var cancellations = Enumerable.Range(0, AgentOptions.MaximumPromptMemoryWaiters)
            .Select(_ => new CancellationTokenSource())
            .ToArray();
        var waiters = cancellations
            .Select(cancellation => gate.AcquireAsync(1, cancellation.Token).AsTask())
            .ToArray();

        try
        {
            var rejection = Assert.Throws<AgentPromptMemoryAdmissionRejectedException>(() =>
                gate.AcquireAsync(1, CancellationToken.None));

            Assert.Equal(AgentPromptMemoryAdmissionFailure.QueueFull, rejection.Failure);
            Assert.Equal(1, rejection.RequestedCharacters);
            Assert.Equal(1, rejection.CapacityCharacters);
            Assert.Equal(1, gate.ReservedCharacters);
            Assert.Equal(AgentOptions.MaximumPromptMemoryWaiters, gate.WaitingCount);
            Assert.Equal(AgentOptions.MaximumPromptMemoryWaiters, gate.QueuedCharacters);
        }
        finally
        {
            foreach (var cancellation in cancellations)
                cancellation.Cancel();
            await Task.WhenAll(waiters.Select(IgnoreCancellationAsync));
            foreach (var cancellation in cancellations)
                cancellation.Dispose();
        }

        Assert.Equal(0, gate.WaitingCount);
        Assert.Equal(0, gate.QueuedCharacters);
    }

    [Fact]
    public async Task QueueFullTelemetryCallback_DoesNotHoldAdmissionLock()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(
                    instrument.Name,
                    AgentDiagnostics.PromptMemoryAdmissionRejectionMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (!string.Equals(
                    instrument.Name,
                    AgentDiagnostics.PromptMemoryAdmissionRejectionMetricName,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    ReadTag(tags, AgentPromptMemoryTelemetry.ReasonTagName),
                    AgentPromptMemoryTelemetry.QueueFullReason,
                    StringComparison.Ordinal))
            {
                return;
            }

            callbackEntered.TrySetResult();
            _ = releaseCallback.Wait(TimeSpan.FromSeconds(5));
        });
        listener.Start();

        var gate = new AgentPromptMemoryGate(
            capacityCharacters: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMinutes(1));
        var holder = await gate.AcquireAsync(1, CancellationToken.None);
        using var waiterCancellation = new CancellationTokenSource();
        var queued = gate.AcquireAsync(1, waiterCancellation.Token).AsTask();
        var rejected = Task.Run(() => Assert.Throws<AgentPromptMemoryAdmissionRejectedException>(() =>
            gate.AcquireAsync(1, CancellationToken.None)));

        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(rejected.IsCompleted);

            await Task.Run(holder.Dispose).WaitAsync(TimeSpan.FromSeconds(1));
            using var granted = await queued.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            releaseCallback.Set();
            holder.Dispose();
            waiterCancellation.Cancel();
            await IgnoreCancellationAsync(queued);
        }

        var rejection = await rejected.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(AgentPromptMemoryAdmissionFailure.QueueFull, rejection.Failure);
    }

    [Fact]
    public async Task CapacityTimeout_IsDefinitiveAndDisposesTimeoutSource()
    {
        using var timeout = new CancellationTokenSource();
        var gate = new AgentPromptMemoryGate(
            1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5),
            _ => timeout);
        using var holder = await gate.AcquireAsync(1, CancellationToken.None);
        var waiter = gate.AcquireAsync(1, CancellationToken.None).AsTask();

        timeout.Cancel();

        var rejection = await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(() => waiter);
        Assert.Equal(AgentPromptMemoryAdmissionFailure.CapacityTimeout, rejection.Failure);
        Assert.Equal(1, rejection.RequestedCharacters);
        Assert.Equal(1, rejection.CapacityCharacters);
        Assert.Equal(1, gate.ReservedCharacters);
        Assert.Equal(0, gate.QueuedCharacters);
        Assert.Equal(0, gate.WaitingCount);
        Assert.Throws<ObjectDisposedException>(() => timeout.CancelAfter(TimeSpan.FromSeconds(1)));

        holder.Dispose();
        using var fullCapacity = await gate.AcquireAsync(1, CancellationToken.None);
    }

    [Fact]
    public async Task ConfiguredAdmissionTimeout_ExpiresWithoutCallerCancellation()
    {
        var gate = new AgentPromptMemoryGate(
            1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(25));
        using var holder = await gate.AcquireAsync(1, CancellationToken.None);
        var waiter = gate.AcquireAsync(1, CancellationToken.None).AsTask();

        var rejection = await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(() =>
            waiter.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(AgentPromptMemoryAdmissionFailure.CapacityTimeout, rejection.Failure);
        Assert.Equal(0, gate.WaitingCount);
        Assert.Equal(0, gate.QueuedCharacters);
        Assert.Equal(1, gate.ReservedCharacters);
    }

    [Fact]
    public async Task CancellationRacingGrant_ReleasesExactlyOnce()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var gate = CreateGate(1);
            var holder = await gate.AcquireAsync(1, CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            var waiter = gate.AcquireAsync(1, cancellation.Token).AsTask();

            await Task.WhenAll(
                Task.Run(holder.Dispose),
                Task.Run(cancellation.Cancel));

            try
            {
                using var granted = await waiter.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException)
            {
                // Cancellation and grant are both valid winners.
            }

            Assert.Equal(0, gate.ReservedCharacters);
            Assert.Equal(0, gate.QueuedCharacters);
            Assert.Equal(0, gate.WaitingCount);
        }
    }

    [Fact]
    public async Task TimeoutRacingGrant_ReleasesExactlyOnce()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            using var timeout = new CancellationTokenSource();
            var gate = new AgentPromptMemoryGate(
                1,
                maximumWaiters: 1,
                admissionTimeout: TimeSpan.FromSeconds(5),
                _ => timeout);
            var holder = await gate.AcquireAsync(1, CancellationToken.None);
            var waiter = gate.AcquireAsync(1, CancellationToken.None).AsTask();

            await Task.WhenAll(
                Task.Run(holder.Dispose),
                Task.Run(() => TryCancel(timeout)));

            try
            {
                using var granted = await waiter.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (AgentPromptMemoryAdmissionRejectedException rejection)
            {
                Assert.Equal(AgentPromptMemoryAdmissionFailure.CapacityTimeout, rejection.Failure);
            }

            Assert.Equal(0, gate.ReservedCharacters);
            Assert.Equal(0, gate.QueuedCharacters);
            Assert.Equal(0, gate.WaitingCount);
        }
    }

    [Fact]
    public async Task RegistrationSetupFailure_RemovesWaiterAndPreservesOriginalFailure()
    {
        using var disposedTimeout = new CancellationTokenSource();
        disposedTimeout.Dispose();
        var gate = new AgentPromptMemoryGate(
            1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5),
            _ => disposedTimeout);
        var holder = await gate.AcquireAsync(1, CancellationToken.None);
        using var callerCancellation = new CancellationTokenSource();

        Assert.Throws<ObjectDisposedException>(() =>
            gate.AcquireAsync(1, callerCancellation.Token));
        callerCancellation.Cancel();

        Assert.Equal(1, gate.ReservedCharacters);
        Assert.Equal(0, gate.QueuedCharacters);
        Assert.Equal(0, gate.WaitingCount);
        holder.Dispose();
        using var fullCapacity = await gate.AcquireAsync(1, CancellationToken.None);
    }

    [Fact]
    public async Task Telemetry_TracksCurrentStateAndFixedTerminalReasons()
    {
        var gaugeMeasurements = new ConcurrentQueue<GaugeMeasurement>();
        var rejectionMeasurements = new ConcurrentQueue<TaggedLongMeasurement>();
        var waitMeasurements = new ConcurrentQueue<TaggedDoubleMeasurement>();
        using var listener = ListenForPromptMemoryMetrics(
            gaugeMeasurements,
            rejectionMeasurements,
            waitMeasurements);
        AssertState(listener, gaugeMeasurements, reserved: 0, queued: 0, waiters: 0);

        using var firstTimeout = new CancellationTokenSource();
        using var secondTimeout = new CancellationTokenSource();
        var timeouts = new Queue<CancellationTokenSource>([firstTimeout, secondTimeout]);
        var gate = new AgentPromptMemoryGate(
            1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5),
            _ => timeouts.Dequeue());
        var holder = await gate.AcquireAsync(1, CancellationToken.None);
        var timedOut = gate.AcquireAsync(1, CancellationToken.None).AsTask();
        AssertState(listener, gaugeMeasurements, reserved: 1, queued: 1, waiters: 1);

        _ = Assert.Throws<AgentPromptMemoryAdmissionRejectedException>(() =>
            gate.AcquireAsync(1, CancellationToken.None));
        firstTimeout.Cancel();
        await Assert.ThrowsAsync<AgentPromptMemoryAdmissionRejectedException>(() => timedOut);
        AssertState(listener, gaugeMeasurements, reserved: 1, queued: 0, waiters: 0);

        holder.Dispose();
        holder = await gate.AcquireAsync(1, CancellationToken.None);
        using var callerCancellation = new CancellationTokenSource();
        var cancelled = gate.AcquireAsync(1, callerCancellation.Token).AsTask();
        callerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        holder.Dispose();
        AssertState(listener, gaugeMeasurements, reserved: 0, queued: 0, waiters: 0);

        var rejectionReasons = rejectionMeasurements
            .Select(static measurement => measurement.TagValue)
            .ToArray();
        Assert.Equal(3, rejectionReasons.Length);
        Assert.Contains(AgentPromptMemoryTelemetry.QueueFullReason, rejectionReasons);
        Assert.Contains(AgentPromptMemoryTelemetry.CapacityTimeoutReason, rejectionReasons);
        Assert.Contains(AgentPromptMemoryTelemetry.CancelledReason, rejectionReasons);
        Assert.All(rejectionMeasurements, static measurement =>
        {
            Assert.Equal(1, measurement.Value);
            Assert.Equal(1, measurement.TagCount);
        });

        var waitOutcomes = waitMeasurements
            .Select(static measurement => measurement.TagValue)
            .ToArray();
        Assert.Equal(2, waitOutcomes.Length);
        Assert.Contains(AgentPromptMemoryTelemetry.CapacityTimeoutOutcome, waitOutcomes);
        Assert.Contains(AgentPromptMemoryTelemetry.CancelledOutcome, waitOutcomes);
        Assert.All(waitMeasurements, static measurement =>
        {
            Assert.True(double.IsFinite(measurement.Value));
            Assert.True(measurement.Value >= 0);
            Assert.Equal(1, measurement.TagCount);
        });
    }

    [Fact]
    public void AdmissionWaitHistogram_DeclaresFiveSecondBoundaryAdvice()
    {
        double[] expectedBoundaries =
            [0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];

        Assert.Equal(
            expectedBoundaries,
            Assert.IsType<InstrumentAdvice<double>>(AgentDiagnostics.PromptMemoryAdmissionWait.Advice)
                .HistogramBucketBoundaries);
    }

    [Fact]
    public void CompletedWaiter_DisposesLongLivedCancellationRegistration()
    {
        var (gateReference, cancellation) = CreateCompletedWaiterWithLongLivedToken();
        using (cancellation)
        {
            AssertEventuallyCollected(gateReference);
        }
    }

    [Fact]
    public void TimedOutWaiter_DisposesLongLivedCancellationRegistration()
    {
        var (gateReference, cancellation, timeout) = CreateTimedOutWaiterWithLongLivedToken();
        using (cancellation)
        using (timeout)
        {
            AssertEventuallyCollected(gateReference);
        }
    }

    private static AgentPromptMemoryGate CreateGate(long capacityCharacters) =>
        new(capacityCharacters, maximumWaiters: 8, admissionTimeout: TimeSpan.FromSeconds(5));

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Grant may dispose the timeout source before the racing test callback runs.
        }
    }

    private static MeterListener ListenForPromptMemoryMetrics(
        ConcurrentQueue<GaugeMeasurement> gaugeMeasurements,
        ConcurrentQueue<TaggedLongMeasurement> rejectionMeasurements,
        ConcurrentQueue<TaggedDoubleMeasurement> waitMeasurements)
    {
        var gaugeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            AgentDiagnostics.PromptMemoryCharactersReservedMetricName,
            AgentDiagnostics.PromptMemoryCharactersQueuedMetricName,
            AgentDiagnostics.PromptMemoryWaitersMetricName
        };
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (!string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal))
                return;
            if (gaugeNames.Contains(instrument.Name) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.PromptMemoryAdmissionRejectionMetricName,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.PromptMemoryAdmissionWaitMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (gaugeNames.Contains(instrument.Name))
            {
                gaugeMeasurements.Enqueue(new GaugeMeasurement(instrument.Name, value));
                return;
            }

            rejectionMeasurements.Enqueue(new TaggedLongMeasurement(
                value,
                ReadTag(tags, AgentPromptMemoryTelemetry.ReasonTagName),
                tags.Length));
        });
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            waitMeasurements.Enqueue(new TaggedDoubleMeasurement(
                value,
                ReadTag(tags, AgentPromptMemoryTelemetry.OutcomeTagName),
                tags.Length)));
        listener.Start();
        return listener;
    }

    private static string? ReadTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
        {
            if (string.Equals(tag.Key, name, StringComparison.Ordinal))
                return tag.Value as string;
        }

        return null;
    }

    private static void AssertState(
        MeterListener listener,
        ConcurrentQueue<GaugeMeasurement> measurements,
        long reserved,
        long queued,
        long waiters)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        var values = measurements.ToDictionary(static measurement => measurement.Name, static measurement => measurement.Value);
        Assert.Equal(reserved, values[AgentDiagnostics.PromptMemoryCharactersReservedMetricName]);
        Assert.Equal(queued, values[AgentDiagnostics.PromptMemoryCharactersQueuedMetricName]);
        Assert.Equal(waiters, values[AgentDiagnostics.PromptMemoryWaitersMetricName]);
    }

    private static void AssertEventuallyCollected(WeakReference reference)
    {
        for (var attempt = 0; attempt < 5 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(reference.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference GateReference, CancellationTokenSource Cancellation)
        CreateCompletedWaiterWithLongLivedToken()
    {
        var gate = CreateGate(10);
        var first = gate.AcquireAsync(10, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var cancellation = new CancellationTokenSource();
        var waiting = gate.AcquireAsync(10, cancellation.Token).AsTask();

        first.Dispose();
        using var second = waiting.GetAwaiter().GetResult();
        return (new WeakReference(gate), cancellation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        WeakReference GateReference,
        CancellationTokenSource Cancellation,
        CancellationTokenSource Timeout) CreateTimedOutWaiterWithLongLivedToken()
    {
        var timeout = new CancellationTokenSource();
        var gate = new AgentPromptMemoryGate(
            1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5),
            _ => timeout);
        var holder = gate.AcquireAsync(1, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var cancellation = new CancellationTokenSource();
        var waiting = gate.AcquireAsync(1, cancellation.Token).AsTask();

        timeout.Cancel();
        _ = Assert.Throws<AgentPromptMemoryAdmissionRejectedException>(() =>
            waiting.GetAwaiter().GetResult());
        holder.Dispose();
        return (new WeakReference(gate), cancellation, timeout);
    }

    private sealed record GaugeMeasurement(string Name, long Value);
    private sealed record TaggedLongMeasurement(long Value, string? TagValue, int TagCount);
    private sealed record TaggedDoubleMeasurement(double Value, string? TagValue, int TagCount);
}
