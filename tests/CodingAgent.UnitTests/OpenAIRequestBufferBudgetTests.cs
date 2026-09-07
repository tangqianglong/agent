using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIRequestBufferBudgetTests
{
    [Fact]
    public async Task AcquireAndRelease_TracksExactReservedBytes()
    {
        var budget = CreateBudget(capacityBytes: 10);

        using (var lease = await budget.AcquireAsync(7, CancellationToken.None))
        {
            Assert.Equal(7, budget.ReservedBytes);
            Assert.Equal(0, budget.WaitingCount);
        }

        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void AdmissionWaitHistograms_DeclareShortSecondBucketAdvice()
    {
        double[] expectedBoundaries =
            [0, 0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];

        Assert.Equal(
            expectedBoundaries,
            Assert.IsType<InstrumentAdvice<double>>(AgentDiagnostics.OpenAIRequestBufferAdmissionWait.Advice)
                .HistogramBucketBoundaries);
        Assert.Equal(
            expectedBoundaries,
            Assert.IsType<InstrumentAdvice<double>>(AgentDiagnostics.OpenAIResponseBufferAdmissionWait.Advice)
                .HistogramBucketBoundaries);
    }

    [Fact]
    public async Task WeightedFifo_DoesNotLetSmallerTailBypassHead()
    {
        var budget = CreateBudget(capacityBytes: 10);
        var holder = await budget.AcquireAsync(8, CancellationToken.None);
        var headTask = budget.AcquireAsync(7, CancellationToken.None).AsTask();
        var tailTask = budget.AcquireAsync(2, CancellationToken.None).AsTask();

        Assert.Equal(2, budget.WaitingCount);
        Assert.False(headTask.IsCompleted);
        Assert.False(tailTask.IsCompleted);

        holder.Dispose();
        using var head = await headTask;
        using var tail = await tailTask;

        Assert.Equal(9, budget.ReservedBytes);
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task CancellingHead_RemovesItAndDispatchesFollowingWaiter()
    {
        var budget = CreateBudget(capacityBytes: 10);
        using var holder = await budget.AcquireAsync(8, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var headTask = budget.AcquireAsync(7, cancellation.Token).AsTask();
        var tailTask = budget.AcquireAsync(2, CancellationToken.None).AsTask();

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => headTask);
        using var tail = await tailTask;
        Assert.Equal(10, budget.ReservedBytes);
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task CancellationRacingGrant_ReleasesExactlyOnceWithoutLeakingCapacity()
    {
        var waiterMeasurements = new ConcurrentQueue<long>();
        using var waiterListener = ListenForWaiters(waiterMeasurements);
        Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
        var queuedByteMeasurements = new ConcurrentQueue<long>();
        using var queuedByteListener = ListenForQueuedBytes(queuedByteMeasurements);
        Assert.Equal(0, RecordQueuedBytes(queuedByteListener, queuedByteMeasurements));
        var admissionWaitMeasurements = new ConcurrentQueue<AdmissionWaitMeasurement>();
        using var admissionWaitListener = ListenForAdmissionWaits(admissionWaitMeasurements);

        for (var iteration = 0; iteration < 250; iteration++)
        {
            var budget = CreateBudget(capacityBytes: 1);
            var holder = await budget.AcquireAsync(1, CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            var waiter = budget.AcquireAsync(1, cancellation.Token).AsTask();

            await Task.WhenAll(
                Task.Run(holder.Dispose),
                Task.Run(cancellation.Cancel));

            try
            {
                using var granted = await waiter.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // Cancellation and grant are both valid winners; either path must release exactly once.
            }

            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(0, budget.WaitingCount);
            Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
            Assert.Equal(0, RecordQueuedBytes(queuedByteListener, queuedByteMeasurements));
        }

        Assert.Equal(250, admissionWaitMeasurements.Count);
        Assert.All(admissionWaitMeasurements, measurement =>
        {
            Assert.True(double.IsFinite(measurement.Value));
            Assert.True(measurement.Value >= 0);
            Assert.Equal(1, measurement.TagCount);
            Assert.True(
                measurement.Outcome is OpenAIRequestBufferTelemetry.GrantedOutcome or
                    OpenAIRequestBufferTelemetry.CancelledOutcome);
        });
    }

    [Fact]
    public async Task FullQueue_IsRejectedImmediatelyWithoutChangingReservation()
    {
        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();

        var exception = Assert.Throws<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));

        Assert.Equal(OpenAIRequestBufferAdmissionFailure.QueueFull, exception.Failure);
        Assert.Equal(1, exception.RequestedBytes);
        Assert.Equal(1, exception.CapacityBytes);
        Assert.Equal(1, budget.ReservedBytes);
        Assert.Equal(1, budget.WaitingCount);

        holder.Dispose();
        using var granted = await queued;
    }

    [Fact]
    public async Task CapacityWait_IsBoundedByAdmissionTimeout()
    {
        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None).AsTask());

        Assert.Equal(OpenAIRequestBufferAdmissionFailure.CapacityTimeout, exception.Failure);
        Assert.Equal(1, budget.ReservedBytes);
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task WaitersGauge_TracksCancellationTimeoutQueueFullAndGrantExactly()
    {
        var measurements = new ConcurrentQueue<long>();
        using var listener = ListenForWaiters(measurements);
        Assert.Equal(0, RecordWaiters(listener, measurements));
        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(200));
        var holder = await budget.AcquireAsync(1, CancellationToken.None);

        using (var cancellation = new CancellationTokenSource())
        {
            var cancelled = budget.AcquireAsync(1, cancellation.Token).AsTask();
            Assert.Equal(1, RecordWaiters(listener, measurements));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.Equal(0, RecordWaiters(listener, measurements));
        }

        var timedOut = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.Equal(1, RecordWaiters(listener, measurements));
        await Assert.ThrowsAsync<OpenAIRequestBufferAdmissionRejectedException>(() => timedOut);
        Assert.Equal(0, RecordWaiters(listener, measurements));

        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.Equal(1, RecordWaiters(listener, measurements));
        var rejection = Assert.Throws<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal(OpenAIRequestBufferAdmissionFailure.QueueFull, rejection.Failure);
        Assert.Equal(1, RecordWaiters(listener, measurements));

        holder.Dispose();
        using var granted = await queued;
        Assert.Equal(0, RecordWaiters(listener, measurements));
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task QueuedBytesGauge_TracksWeightedDemandAcrossTerminalPaths()
    {
        var measurements = new ConcurrentQueue<long>();
        using var listener = ListenForQueuedBytes(measurements);
        Assert.Equal(0, RecordQueuedBytes(listener, measurements));

        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 10,
            maximumWaiters: 2,
            admissionTimeout: TimeSpan.FromMilliseconds(200));
        var holder = await budget.AcquireAsync(10, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var head = budget.AcquireAsync(7, cancellation.Token).AsTask();
        var tail = budget.AcquireAsync(2, CancellationToken.None).AsTask();

        Assert.Equal(9, RecordQueuedBytes(listener, measurements));
        var rejection = Assert.Throws<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal(OpenAIRequestBufferAdmissionFailure.QueueFull, rejection.Failure);
        Assert.Equal(9, RecordQueuedBytes(listener, measurements));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => head);
        Assert.Equal(2, RecordQueuedBytes(listener, measurements));

        holder.Dispose();
        using (var granted = await tail)
            Assert.Equal(0, RecordQueuedBytes(listener, measurements));

        var timeoutBudget = new OpenAIRequestBufferBudget(
            capacityBytes: 5,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        using var timeoutHolder = await timeoutBudget.AcquireAsync(5, CancellationToken.None);
        var timedOut = timeoutBudget.AcquireAsync(3, CancellationToken.None).AsTask();
        Assert.Equal(3, RecordQueuedBytes(listener, measurements));
        await Assert.ThrowsAsync<OpenAIRequestBufferAdmissionRejectedException>(() => timedOut);
        Assert.Equal(0, RecordQueuedBytes(listener, measurements));

        var setupFailureBudget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5),
            static _ => throw new InvalidOperationException("simulated admission timer setup failure"));
        using var setupHolder = await setupFailureBudget.AcquireAsync(1, CancellationToken.None);
        _ = Assert.Throws<InvalidOperationException>(() =>
            setupFailureBudget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal(0, RecordQueuedBytes(listener, measurements));

        using var fastPath = await budget.AcquireAsync(4, CancellationToken.None);
        Assert.Equal(0, RecordQueuedBytes(listener, measurements));
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        _ = Assert.ThrowsAny<OperationCanceledException>(() =>
            budget.AcquireAsync(1, preCancelled.Token));
        Assert.Equal(0, RecordQueuedBytes(listener, measurements));
    }

    [Fact]
    public async Task WaitersGauge_HostileListenerDoesNotCorruptQueueOrNextSnapshot()
    {
        var measurements = new ConcurrentQueue<long>();
        using var healthyListener = ListenForWaiters(measurements);
        Assert.Equal(0, RecordWaiters(healthyListener, measurements));
        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.Equal(1, RecordWaiters(healthyListener, measurements));

        using (var hostileListener = new MeterListener())
        {
            var instrumentName = AgentDiagnostics.OpenAIRequestBufferWaiters.Name;
            hostileListener.InstrumentPublished = (instrument, current) =>
            {
                if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                    string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            };
            hostileListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
                throw new InvalidOperationException("simulated hostile waiter metric listener"));
            hostileListener.Start();
            try
            {
                hostileListener.RecordObservableInstruments();
            }
            catch (Exception)
            {
                // A hostile observer may fail its own collection but cannot mutate admission state.
            }
        }

        Assert.Equal(1, RecordWaiters(healthyListener, measurements));
        Assert.Equal(1, budget.WaitingCount);
        holder.Dispose();
        using var granted = await queued;
        Assert.Equal(0, RecordWaiters(healthyListener, measurements));
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task AdmissionWaitHistogram_RecordsOnlyActuallyQueuedFixedTerminalOutcomes()
    {
        var measurements = new ConcurrentQueue<AdmissionWaitMeasurement>();
        using var listener = ListenForAdmissionWaits(measurements);
        var fastBudget = CreateBudget(capacityBytes: 1);

        using (await fastBudget.AcquireAsync(0, CancellationToken.None))
        {
        }

        using (await fastBudget.AcquireAsync(1, CancellationToken.None))
        {
        }

        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            _ = Assert.ThrowsAny<OperationCanceledException>(() =>
                fastBudget.AcquireAsync(1, preCancelled.Token));
        }

        Assert.Empty(measurements);

        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        var holder = await budget.AcquireAsync(1, CancellationToken.None);

        using (var cancellation = new CancellationTokenSource())
        {
            var cancelled = budget.AcquireAsync(1, cancellation.Token).AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }

        var timedOut = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        await Assert.ThrowsAsync<OpenAIRequestBufferAdmissionRejectedException>(() => timedOut);

        var grantedTask = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        var countBeforeQueueFull = measurements.Count;
        _ = Assert.Throws<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal(countBeforeQueueFull, measurements.Count);
        holder.Dispose();
        using var granted = await grantedTask;

        var setupFailureBudget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5),
            static _ => throw new InvalidOperationException("simulated admission timer setup failure"));
        using var setupHolder = await setupFailureBudget.AcquireAsync(1, CancellationToken.None);
        var setupException = Assert.Throws<InvalidOperationException>(() =>
            setupFailureBudget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal("simulated admission timer setup failure", setupException.Message);
        Assert.Equal(0, setupFailureBudget.WaitingCount);

        Assert.Equal(4, measurements.Count);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIRequestBufferTelemetry.CancelledOutcome);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIRequestBufferTelemetry.CapacityTimeoutOutcome);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIRequestBufferTelemetry.GrantedOutcome);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIRequestBufferTelemetry.SetupFailureOutcome);
        Assert.All(measurements, measurement =>
        {
            Assert.True(double.IsFinite(measurement.Value));
            Assert.True(measurement.Value >= 0);
            Assert.Equal(1, measurement.TagCount);
        });
    }

    [Fact]
    public async Task AdmissionWaitHistogram_HostileListenerCannotChangeAdmissionAndHealthyListenerStillWorks()
    {
        using (var hostileListener = new MeterListener())
        {
            var instrumentName = AgentDiagnostics.OpenAIRequestBufferAdmissionWait.Name;
            hostileListener.InstrumentPublished = (instrument, current) =>
            {
                if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                    string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
                {
                    current.EnableMeasurementEvents(instrument);
                }
            };
            hostileListener.SetMeasurementEventCallback<double>((_, _, _, _) =>
                throw new InvalidOperationException("simulated hostile admission wait listener"));
            hostileListener.Start();

            var hostileBudget = CreateBudget(capacityBytes: 1);
            var holder = await hostileBudget.AcquireAsync(1, CancellationToken.None);
            var queued = hostileBudget.AcquireAsync(1, CancellationToken.None).AsTask();
            holder.Dispose();
            using var granted = await queued;
            Assert.Equal(0, hostileBudget.WaitingCount);
        }

        var measurements = new ConcurrentQueue<AdmissionWaitMeasurement>();
        using var healthyListener = ListenForAdmissionWaits(measurements);
        var healthyBudget = CreateBudget(capacityBytes: 1);
        var healthyHolder = await healthyBudget.AcquireAsync(1, CancellationToken.None);
        var healthyQueued = healthyBudget.AcquireAsync(1, CancellationToken.None).AsTask();
        healthyHolder.Dispose();
        using var healthyGranted = await healthyQueued;

        var measurement = Assert.Single(measurements);
        Assert.Equal(OpenAIRequestBufferTelemetry.GrantedOutcome, measurement.Outcome);
        Assert.True(measurement.Value >= 0);
        Assert.Equal(1, measurement.TagCount);
    }

    [Fact]
    public async Task TimeoutRacingGrant_ReleasesExactlyOnceWithoutLeakingCapacity()
    {
        var waiterMeasurements = new ConcurrentQueue<long>();
        using var waiterListener = ListenForWaiters(waiterMeasurements);
        Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
        var queuedByteMeasurements = new ConcurrentQueue<long>();
        using var queuedByteListener = ListenForQueuedBytes(queuedByteMeasurements);
        Assert.Equal(0, RecordQueuedBytes(queuedByteListener, queuedByteMeasurements));
        var admissionWaitMeasurements = new ConcurrentQueue<AdmissionWaitMeasurement>();
        using var admissionWaitListener = ListenForAdmissionWaits(admissionWaitMeasurements);

        for (var iteration = 0; iteration < 100; iteration++)
        {
            var budget = new OpenAIRequestBufferBudget(
                capacityBytes: 1,
                maximumWaiters: 1,
                admissionTimeout: TimeSpan.FromMilliseconds(15));
            var holder = await budget.AcquireAsync(1, CancellationToken.None);
            var waiter = budget.AcquireAsync(1, CancellationToken.None).AsTask();
            var releaseDelay = iteration % 3 switch
            {
                0 => 10,
                1 => 15,
                _ => 20
            };
            var release = Task.Run(async () =>
            {
                await Task.Delay(releaseDelay);
                holder.Dispose();
            });

            try
            {
                using var granted = await waiter.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OpenAIRequestBufferAdmissionRejectedException exception)
            {
                Assert.Equal(OpenAIRequestBufferAdmissionFailure.CapacityTimeout, exception.Failure);
            }

            await release;
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(0, budget.WaitingCount);
            Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
            Assert.Equal(0, RecordQueuedBytes(queuedByteListener, queuedByteMeasurements));
        }

        Assert.Equal(100, admissionWaitMeasurements.Count);
        Assert.All(admissionWaitMeasurements, measurement =>
        {
            Assert.True(double.IsFinite(measurement.Value));
            Assert.True(measurement.Value >= 0);
            Assert.Equal(1, measurement.TagCount);
            Assert.True(
                measurement.Outcome is OpenAIRequestBufferTelemetry.GrantedOutcome or
                    OpenAIRequestBufferTelemetry.CapacityTimeoutOutcome);
        });
    }

    [Fact]
    public async Task CapacityGrowth_IsFailFastAndExact()
    {
        var budget = CreateBudget(capacityBytes: 10);
        using var lease = await budget.AcquireAsync(6, CancellationToken.None);

        Assert.False(budget.TryReserveAdditional(lease, 5));
        Assert.Equal(6, budget.ReservedBytes);
        Assert.True(budget.TryReserveAdditional(lease, 4));
        Assert.Equal(10, budget.ReservedBytes);

        budget.ReleaseBytes(lease, 4);
        Assert.Equal(6, budget.ReservedBytes);
    }

    [Fact]
    public async Task SharedHandlerBudget_RejectsSecondRequestBeforeDispatchAndRetainsLeaseUntilContentDisposal()
    {
        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 8,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        var firstInner = new BlockingHandler();
        var secondInner = new CountingHandler();
        using var firstInvoker = CreateInvoker(firstInner, budget, maximumBytes: 8);
        using var secondInvoker = CreateInvoker(secondInner, budget, maximumBytes: 8);
        var firstRequest = CreateRequest(new ByteArrayContent(new byte[8]));
        using var secondRequest = CreateRequest(new ByteArrayContent(new byte[8]));

        var firstSend = firstInvoker.SendAsync(firstRequest, CancellationToken.None);
        await firstInner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var exception = await Assert.ThrowsAsync<OpenAIRequestBufferAdmissionRejectedException>(() =>
            secondInvoker.SendAsync(secondRequest, CancellationToken.None));

        Assert.Equal(OpenAIRequestBufferAdmissionFailure.CapacityTimeout, exception.Failure);
        Assert.Equal(0, secondInner.CallCount);
        Assert.Equal(8, budget.ReservedBytes);

        firstInner.Release.TrySetResult();
        using var firstResponse = await firstSend;
        Assert.Equal(8, budget.ReservedBytes);

        firstRequest.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task HostileMetricListener_DoesNotChangeQueueFullDecision()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIRequestBufferAdmissionRejectionMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated hostile metric listener"));
        listener.Start();

        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();

        var exception = Assert.Throws<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));

        Assert.Equal(OpenAIRequestBufferAdmissionFailure.QueueFull, exception.Failure);
        holder.Dispose();
        using var granted = await queued;
    }

    [Fact]
    public async Task AdmissionMetrics_UseOnlyFixedReasonTag()
    {
        var measurements = new ConcurrentQueue<AdmissionMeasurement>();
        using var listener = ListenForAdmissionRejections(measurements);
        var budget = new OpenAIRequestBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var cancelled = budget.AcquireAsync(1, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        var timedOut = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        await Assert.ThrowsAsync<OpenAIRequestBufferAdmissionRejectedException>(() => timedOut);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        _ = Assert.Throws<OpenAIRequestBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));

        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Reason: OpenAIRequestBufferTelemetry.CapacityTimeoutReason, TagCount: 1 });
        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Reason: OpenAIRequestBufferTelemetry.QueueFullReason, TagCount: 1 });
        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Reason: OpenAIRequestBufferTelemetry.CancelledReason, TagCount: 1 });

        holder.Dispose();
        using var granted = await queued;
    }

    [Fact]
    public async Task ReservedBytesGauge_ReturnsToZeroAfterLeaseDisposal()
    {
        var measurements = new ConcurrentQueue<long>();
        using var listener = ListenForReservedBytes(measurements);
        Assert.Equal(0, RecordReservedBytes(listener, measurements));
        var budget = CreateBudget(capacityBytes: 10);

        var lease = await budget.AcquireAsync(7, CancellationToken.None);
        Assert.Equal(7, RecordReservedBytes(listener, measurements));

        lease.Dispose();
        Assert.Equal(0, RecordReservedBytes(listener, measurements));
        Assert.Equal(0, budget.ReservedBytes);
    }

    private static OpenAIRequestBufferBudget CreateBudget(long capacityBytes) =>
        new(capacityBytes, maximumWaiters: 8, admissionTimeout: TimeSpan.FromSeconds(5));

    private static HttpMessageInvoker CreateInvoker(
        HttpMessageHandler innerHandler,
        OpenAIRequestBufferBudget budget,
        int maximumBytes) =>
        new(
            new OpenAIRequestBodyLimitHandler(innerHandler, maximumBytes, budget),
            disposeHandler: true);

    private static HttpRequestMessage CreateRequest(HttpContent content) =>
        new(HttpMethod.Post, "https://provider.example/v1/chat/completions")
        {
            Content = content
        };

    private static MeterListener ListenForAdmissionRejections(
        ConcurrentQueue<AdmissionMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIRequestBufferAdmissionRejectionMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? reason = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, OpenAIRequestBufferTelemetry.ReasonTagName, StringComparison.Ordinal))
                    reason = tag.Value as string;
            }

            measurements.Enqueue(new AdmissionMeasurement(value, reason, tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForAdmissionWaits(
        ConcurrentQueue<AdmissionWaitMeasurement> measurements)
    {
        var instrumentName = AgentDiagnostics.OpenAIRequestBufferAdmissionWait.Name;
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            string? outcome = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, OpenAIRequestBufferTelemetry.OutcomeTagName, StringComparison.Ordinal))
                    outcome = tag.Value as string;
            }

            measurements.Enqueue(new AdmissionWaitMeasurement(value, outcome, tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForWaiters(ConcurrentQueue<long> measurements)
    {
        var instrumentName = AgentDiagnostics.OpenAIRequestBufferWaiters.Name;
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    instrumentName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => measurements.Enqueue(value));
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForQueuedBytes(ConcurrentQueue<long> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIRequestBufferBytesQueuedMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => measurements.Enqueue(value));
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForReservedBytes(ConcurrentQueue<long> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIRequestBufferBytesReservedMetricName,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => measurements.Enqueue(value));
        listener.Start();
        return listener;
    }

    private static long RecordWaiters(
        MeterListener listener,
        ConcurrentQueue<long> measurements)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        return Assert.Single(measurements.ToArray());
    }

    private static long RecordQueuedBytes(
        MeterListener listener,
        ConcurrentQueue<long> measurements)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        return Assert.Single(measurements.ToArray());
    }

    private static long RecordReservedBytes(
        MeterListener listener,
        ConcurrentQueue<long> measurements)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        return Assert.Single(measurements.ToArray());
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed record AdmissionMeasurement(long Value, string? Reason, int TagCount);
    private sealed record AdmissionWaitMeasurement(double Value, string? Outcome, int TagCount);
}
