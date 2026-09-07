using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Agents;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class OpenAIResponseBufferBudgetTests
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
    public async Task CancellationRacingGrant_ReleasesExactlyOnceWithoutLeakingCapacity()
    {
        var waiterMeasurements = new ConcurrentQueue<long>();
        using var waiterListener = ListenForWaiters(waiterMeasurements);
        Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
        var admissionWaitMeasurements = new ConcurrentQueue<AdmissionWaitMeasurement>();
        using var admissionWaitListener = ListenForAdmissionWaits(admissionWaitMeasurements);

        for (var iteration = 0; iteration < 100; iteration++)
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
        }

        Assert.Equal(100, admissionWaitMeasurements.Count);
        Assert.All(admissionWaitMeasurements, measurement =>
        {
            Assert.True(double.IsFinite(measurement.Value));
            Assert.True(measurement.Value >= 0);
            Assert.Equal(1, measurement.TagCount);
            Assert.True(
                measurement.Outcome is OpenAIResponseBufferTelemetry.GrantedOutcome or
                    OpenAIResponseBufferTelemetry.CancelledOutcome);
        });
    }

    [Fact]
    public async Task FullQueue_IsRejectedImmediatelyWithoutChangingReservation()
    {
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();

        var exception = Assert.Throws<OpenAIResponseBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));

        Assert.Equal(OpenAIResponseBufferAdmissionFailure.QueueFull, exception.Failure);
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
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None).AsTask());

        Assert.Equal(OpenAIResponseBufferAdmissionFailure.CapacityTimeout, exception.Failure);
        Assert.Equal(1, budget.ReservedBytes);
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task WaitersGauge_TracksCancellationTimeoutQueueFullAndGrantExactly()
    {
        var measurements = new ConcurrentQueue<long>();
        using var listener = ListenForWaiters(measurements);
        Assert.Equal(0, RecordWaiters(listener, measurements));
        var budget = new OpenAIResponseBufferBudget(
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
        await Assert.ThrowsAsync<OpenAIResponseBufferAdmissionRejectedException>(() => timedOut);
        Assert.Equal(0, RecordWaiters(listener, measurements));

        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.Equal(1, RecordWaiters(listener, measurements));
        var rejection = Assert.Throws<OpenAIResponseBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal(OpenAIResponseBufferAdmissionFailure.QueueFull, rejection.Failure);
        Assert.Equal(1, RecordWaiters(listener, measurements));

        holder.Dispose();
        using var granted = await queued;
        Assert.Equal(0, RecordWaiters(listener, measurements));
        Assert.Equal(0, budget.WaitingCount);
    }

    [Fact]
    public async Task WaitersGauge_HostileListenerDoesNotCorruptQueueOrNextSnapshot()
    {
        var measurements = new ConcurrentQueue<long>();
        using var healthyListener = ListenForWaiters(measurements);
        Assert.Equal(0, RecordWaiters(healthyListener, measurements));
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromSeconds(5));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.Equal(1, RecordWaiters(healthyListener, measurements));

        using (var hostileListener = new MeterListener())
        {
            var instrumentName = AgentDiagnostics.OpenAIResponseBufferWaiters.Name;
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

        var budget = new OpenAIResponseBufferBudget(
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
        await Assert.ThrowsAsync<OpenAIResponseBufferAdmissionRejectedException>(() => timedOut);

        var grantedTask = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        var countBeforeQueueFull = measurements.Count;
        _ = Assert.Throws<OpenAIResponseBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));
        Assert.Equal(countBeforeQueueFull, measurements.Count);
        holder.Dispose();
        using var granted = await grantedTask;

        var setupFailureBudget = new OpenAIResponseBufferBudget(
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
            measurement.Outcome == OpenAIResponseBufferTelemetry.CancelledOutcome);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIResponseBufferTelemetry.CapacityTimeoutOutcome);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIResponseBufferTelemetry.GrantedOutcome);
        Assert.Single(measurements, measurement =>
            measurement.Outcome == OpenAIResponseBufferTelemetry.SetupFailureOutcome);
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
            var instrumentName = AgentDiagnostics.OpenAIResponseBufferAdmissionWait.Name;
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
        Assert.Equal(OpenAIResponseBufferTelemetry.GrantedOutcome, measurement.Outcome);
        Assert.True(measurement.Value >= 0);
        Assert.Equal(1, measurement.TagCount);
    }

    [Fact]
    public async Task TimeoutRacingGrant_ReleasesExactlyOnceWithoutLeakingCapacity()
    {
        var waiterMeasurements = new ConcurrentQueue<long>();
        using var waiterListener = ListenForWaiters(waiterMeasurements);
        Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
        var admissionWaitMeasurements = new ConcurrentQueue<AdmissionWaitMeasurement>();
        using var admissionWaitListener = ListenForAdmissionWaits(admissionWaitMeasurements);

        for (var iteration = 0; iteration < 100; iteration++)
        {
            var budget = new OpenAIResponseBufferBudget(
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
            catch (OpenAIResponseBufferAdmissionRejectedException exception)
            {
                Assert.Equal(OpenAIResponseBufferAdmissionFailure.CapacityTimeout, exception.Failure);
            }

            await release;
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Equal(0, budget.WaitingCount);
            Assert.Equal(0, RecordWaiters(waiterListener, waiterMeasurements));
        }

        Assert.Equal(100, admissionWaitMeasurements.Count);
        Assert.All(admissionWaitMeasurements, measurement =>
        {
            Assert.True(double.IsFinite(measurement.Value));
            Assert.True(measurement.Value >= 0);
            Assert.Equal(1, measurement.TagCount);
            Assert.True(
                measurement.Outcome is OpenAIResponseBufferTelemetry.GrantedOutcome or
                    OpenAIResponseBufferTelemetry.CapacityTimeoutOutcome);
        });
    }

    [Fact]
    public async Task SharedHandlerBudget_RejectsSecondResponseAfterDispatchAndRetainsFirstLeaseUntilDisposal()
    {
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: 8,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        var firstInner = new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1])
        });
        var rejectedContent = new TrackingDisposeContent([2]);
        var secondInner = new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = rejectedContent
        });
        using var firstInvoker = CreateInvoker(firstInner, budget, maximumBytes: 8);
        using var secondInvoker = CreateInvoker(secondInner, budget, maximumBytes: 8);
        using var firstRequest = CreateRequest();
        using var secondRequest = CreateRequest();

        var firstResponse = await firstInvoker.SendAsync(firstRequest, CancellationToken.None);
        Assert.Equal(8, budget.ReservedBytes);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBufferAdmissionRejectedException>(() =>
            secondInvoker.SendAsync(secondRequest, CancellationToken.None));

        Assert.Equal(OpenAIResponseBufferAdmissionFailure.CapacityTimeout, exception.Failure);
        Assert.Equal(1, firstInner.CallCount);
        Assert.Equal(1, secondInner.CallCount);
        Assert.True(rejectedContent.Disposed);
        Assert.Equal(8, budget.ReservedBytes);

        firstResponse.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task AdmissionFailure_HostileRejectedContentDisposalDoesNotMaskDecisionOrLeakHeldReservation()
    {
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: 8,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        var firstInner = new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1])
        });
        var hostileContent = new ThrowingDisposeContent([2]);
        var secondInner = new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = hostileContent
        });
        using var firstInvoker = CreateInvoker(firstInner, budget, maximumBytes: 8);
        using var secondInvoker = CreateInvoker(secondInner, budget, maximumBytes: 8);
        using var firstRequest = CreateRequest();
        using var secondRequest = CreateRequest();

        var firstResponse = await firstInvoker.SendAsync(firstRequest, CancellationToken.None);
        Assert.Equal(8, budget.ReservedBytes);

        var exception = await Assert.ThrowsAsync<OpenAIResponseBufferAdmissionRejectedException>(() =>
            secondInvoker.SendAsync(secondRequest, CancellationToken.None));

        Assert.Equal(OpenAIResponseBufferAdmissionFailure.CapacityTimeout, exception.Failure);
        Assert.Equal(1, hostileContent.DisposeCount);
        Assert.Equal(8, budget.ReservedBytes);

        firstResponse.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task SuccessfulResponse_HostileContentDisposalStillReleasesReservationExactlyOnce()
    {
        var budget = CreateBudget(capacityBytes: 8);
        var hostileContent = new ThrowingDisposeContent("ok"u8.ToArray());
        using var invoker = CreateInvoker(
            new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = hostileContent
            }),
            budget,
            maximumBytes: 8);
        using var request = CreateRequest();
        var response = await invoker.SendAsync(request, CancellationToken.None);
        Assert.Equal(8, budget.ReservedBytes);

        var exception = Assert.Throws<InvalidOperationException>(response.Dispose);

        Assert.Equal(ThrowingDisposeContent.ExceptionMessage, exception.Message);
        Assert.Equal(1, hostileContent.DisposeCount);
        Assert.Equal(0, budget.ReservedBytes);

        response.Dispose();
        Assert.Equal(1, hostileContent.DisposeCount);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task SuccessfulBodyRead_RetainsReservationUntilResponseDisposal()
    {
        var budget = CreateBudget(capacityBytes: 8);
        using var invoker = CreateInvoker(
            new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("ok"u8.ToArray())
            }),
            budget,
            maximumBytes: 8);
        using var request = CreateRequest();
        var response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal("ok"u8.ToArray(), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(8, budget.ReservedBytes);

        response.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task BodyReadFailure_ReleasesReservationImmediately()
    {
        var budget = CreateBudget(capacityBytes: 8);
        var source = new ThrowingReadStream();
        using var invoker = CreateInvoker(
            new CountingResponseHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(source)
            }),
            budget,
            maximumBytes: 8);
        using var request = CreateRequest();
        using var response = await invoker.SendAsync(request, CancellationToken.None);
        Assert.Equal(8, budget.ReservedBytes);

        await Assert.ThrowsAsync<InvalidDataException>(() => response.Content.ReadAsByteArrayAsync());

        Assert.True(source.Disposed);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task AdmissionMetrics_UseOnlyFixedReasonTag()
    {
        var measurements = new ConcurrentQueue<AdmissionMeasurement>();
        using var listener = ListenForAdmissionRejections(measurements);
        var budget = new OpenAIResponseBufferBudget(
            capacityBytes: 1,
            maximumWaiters: 1,
            admissionTimeout: TimeSpan.FromMilliseconds(100));
        using var holder = await budget.AcquireAsync(1, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var cancelled = budget.AcquireAsync(1, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        var timedOut = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        await Assert.ThrowsAsync<OpenAIResponseBufferAdmissionRejectedException>(() => timedOut);
        var queued = budget.AcquireAsync(1, CancellationToken.None).AsTask();
        _ = Assert.Throws<OpenAIResponseBufferAdmissionRejectedException>(() =>
            budget.AcquireAsync(1, CancellationToken.None));

        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Reason: OpenAIResponseBufferTelemetry.CapacityTimeoutReason, TagCount: 1 });
        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Reason: OpenAIResponseBufferTelemetry.QueueFullReason, TagCount: 1 });
        Assert.Contains(measurements, measurement =>
            measurement is { Value: 1, Reason: OpenAIResponseBufferTelemetry.CancelledReason, TagCount: 1 });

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

    private static OpenAIResponseBufferBudget CreateBudget(long capacityBytes) =>
        new(capacityBytes, maximumWaiters: 8, admissionTimeout: TimeSpan.FromSeconds(5));

    private static HttpMessageInvoker CreateInvoker(
        HttpMessageHandler innerHandler,
        OpenAIResponseBufferBudget budget,
        int maximumBytes) =>
        new(
            new OpenAIResponseBodyLimitHandler(innerHandler, maximumBytes, budget),
            disposeHandler: true);

    private static HttpRequestMessage CreateRequest() =>
        new(HttpMethod.Post, "https://provider.example/v1/chat/completions");

    private static MeterListener ListenForAdmissionRejections(
        ConcurrentQueue<AdmissionMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIResponseBufferAdmissionRejectionMetricName,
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
                if (string.Equals(tag.Key, OpenAIResponseBufferTelemetry.ReasonTagName, StringComparison.Ordinal))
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
        var instrumentName = AgentDiagnostics.OpenAIResponseBufferAdmissionWait.Name;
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
                if (string.Equals(tag.Key, OpenAIResponseBufferTelemetry.OutcomeTagName, StringComparison.Ordinal))
                    outcome = tag.Value as string;
            }

            measurements.Enqueue(new AdmissionWaitMeasurement(value, outcome, tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static MeterListener ListenForWaiters(ConcurrentQueue<long> measurements)
    {
        var instrumentName = AgentDiagnostics.OpenAIResponseBufferWaiters.Name;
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

    private static MeterListener ListenForReservedBytes(ConcurrentQueue<long> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.OpenAIResponseBufferBytesReservedMetricName,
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

    private static long RecordReservedBytes(
        MeterListener listener,
        ConcurrentQueue<long> measurements)
    {
        measurements.Clear();
        listener.RecordObservableInstruments();
        return Assert.Single(measurements.ToArray());
    }

    private sealed class CountingResponseHandler(Func<HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(responseFactory());
        }
    }

    private sealed class TrackingDisposeContent(byte[] payload) : ByteArrayContent(payload)
    {
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) != 0;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Exchange(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingDisposeContent(byte[] payload) : ByteArrayContent(payload)
    {
        public const string ExceptionMessage = "simulated hostile content disposal";
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Increment(ref _disposeCount);
            base.Dispose(disposing);
            if (disposing)
                throw new InvalidOperationException(ExceptionMessage);
        }
    }

    private sealed class ThrowingReadStream : Stream
    {
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidDataException("simulated provider read failure");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidDataException("simulated provider read failure"));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Exchange(ref _disposed, 1);
            base.Dispose(disposing);
        }
    }

    private sealed record AdmissionMeasurement(long Value, string? Reason, int TagCount);
    private sealed record AdmissionWaitMeasurement(double Value, string? Outcome, int TagCount);
}
