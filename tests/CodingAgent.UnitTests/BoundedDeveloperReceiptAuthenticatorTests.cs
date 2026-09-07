using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class BoundedDeveloperReceiptAuthenticatorTests
{
    private static readonly DeveloperReceiptAuthentication Authentication = new(
        "developer-receipt-authentication/v1",
        "ECDSA_P256_SHA256",
        "test-key",
        1,
        Convert.ToBase64String(new byte[64]));

    [Fact]
    public async Task SignAsync_CompletedProvider_ReleasesSlotAndReturnsAuthentication()
    {
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => ValueTask.FromResult(Authentication)
        };
        using var boundary = CreateBoundary(inner);

        var first = await boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None);
        var second = await boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None);

        Assert.Same(Authentication, first);
        Assert.Same(Authentication, second);
        Assert.Equal(2, inner.AsyncSignCount);
    }

    [Fact]
    public void Sign_SynchronousCompatibilityPath_UsesBoundedAsyncBoundary()
    {
        var inner = new StubAuthenticator();
        using var boundary = CreateBoundary(inner);

        var authentication = boundary.Sign("domain", new byte[] { 1 });

        Assert.Same(Authentication, authentication);
        Assert.Equal(1, inner.AsyncSignCount);
        Assert.Equal(0, inner.SyncSignCount);
    }

    [Fact]
    public async Task SignAsync_NonCooperativeProvider_HardDeadlineRetainsSlotUntilSettlement()
    {
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task)
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, inner.AsyncSignCount);

        providerCompletion.SetResult(Authentication);
        var recovered = await RetryUntilAdmittedAsync(boundary);

        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
    }

    [Fact]
    public async Task SignAsync_CallerCancellationWinsAndRetainsNonCooperativeOperation()
    {
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                providerStarted.TrySetResult();
                return new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task);
            }
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromSeconds(2),
            cancellationGrace: TimeSpan.FromMilliseconds(40));
        using var callerCancellation = new CancellationTokenSource();

        var pending = boundary.SignAsync(
            "domain",
            new byte[] { 1 },
            callerCancellation.Token).AsTask();
        await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        callerCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, inner.AsyncSignCount);

        providerCompletion.SetResult(Authentication);
        var recovered = await RetryUntilAdmittedAsync(boundary);
        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
    }

    [Fact]
    public async Task SignAsync_ProviderHonorsSoftCancellation_MapsToTypedUnavailableAndReleasesSlot()
    {
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = cancellationToken =>
            {
                if (Interlocked.Increment(ref attempt) > 1)
                    return ValueTask.FromResult(Authentication);
                return new ValueTask<DeveloperReceiptAuthentication>(WaitForCancellationAsync(
                    cancellationToken,
                    cancellationObserved));
            }
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var recovered = await boundary.SignAsync(
            "domain",
            new byte[] { 2 },
            CancellationToken.None);
        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
    }

    [Fact]
    public async Task SignAsync_SynchronousProviderBlock_IsolatedAndConcurrencyBounded()
    {
        using var releaseProvider = new ManualResetEventSlim();
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                providerStarted.TrySetResult();
                releaseProvider.Wait();
                return ValueTask.FromResult(Authentication);
            }
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40));

        var pending = boundary.SignAsync(
            "domain",
            new byte[] { 1 },
            CancellationToken.None).AsTask();
        await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => pending);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, inner.AsyncSignCount);

        releaseProvider.Set();
        var recovered = await RetryUntilAdmittedAsync(boundary);
        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
    }


    [Fact]
    public async Task SignAsync_HardDeadlineAndSaturation_ReportBoundedSlotLifecycle()
    {
        var measurements = new ConcurrentQueue<SigningMetricMeasurement>();
        using var listener = ListenForSigningMetrics(measurements);
        var baselineInUse = ReadGauge(
            listener,
            measurements,
            AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name);
        var baselineRetained = ReadGauge(
            listener,
            measurements,
            AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
            reason: "hard-deadline");
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task)
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());

        Assert.Equal(
            baselineInUse + 1,
            ReadGauge(
                listener,
                measurements,
                AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name));
        Assert.Equal(
            baselineRetained + 1,
            ReadGauge(
                listener,
                measurements,
                AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                reason: "hard-deadline"));
        Assert.Single(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderDeadlines.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.Outcome, "abandoned-retained", StringComparison.Ordinal));
        Assert.Single(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderAbandonments.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.Reason, "hard-deadline", StringComparison.Ordinal));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, inner.AsyncSignCount);
        Assert.Single(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderAdmissionRejections.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.Reason, "concurrency-saturated", StringComparison.Ordinal));

        providerCompletion.SetResult(Authentication);
        await WaitUntilAsync(
            () => ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name) == baselineInUse &&
                ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                    reason: "hard-deadline") == baselineRetained,
            TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SignAsync_CallerCancellation_ReportsRetainedSlotUntilSettlement()
    {
        var measurements = new ConcurrentQueue<SigningMetricMeasurement>();
        using var listener = ListenForSigningMetrics(measurements);
        var baselineInUse = ReadGauge(
            listener,
            measurements,
            AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name);
        var baselineRetained = ReadGauge(
            listener,
            measurements,
            AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
            reason: "caller-cancelled");
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                providerStarted.TrySetResult();
                return new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task);
            }
        };
        using var boundary = CreateBoundary(inner);
        using var callerCancellation = new CancellationTokenSource();

        var pending = boundary.SignAsync(
            "domain",
            new byte[] { 1 },
            callerCancellation.Token).AsTask();
        await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        callerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Equal(
            baselineInUse + 1,
            ReadGauge(
                listener,
                measurements,
                AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name));
        Assert.Equal(
            baselineRetained + 1,
            ReadGauge(
                listener,
                measurements,
                AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                reason: "caller-cancelled"));
        Assert.Single(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderAbandonments.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.Reason, "caller-cancelled", StringComparison.Ordinal));

        providerCompletion.SetResult(Authentication);
        await WaitUntilAsync(
            () => ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name) == baselineInUse &&
                ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                    reason: "caller-cancelled") == baselineRetained,
            TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SignAsync_FaultedDeadlineControl_RetainsPhysicalProviderUntilSettlement()
    {
        var expected = new InvalidOperationException("simulated deadline control failure");
        var delayCallCount = 0;
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                providerStarted.TrySetResult();
                return new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task);
            }
        };
        using var boundary = CreateBoundary(
            inner,
            delay: (duration, cancellationToken) => Interlocked.Increment(ref delayCallCount) == 2
                ? Task.FromException(expected)
                : Task.Delay(duration, cancellationToken));

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        Assert.Same(expected, actual);
        await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, inner.AsyncSignCount);

        providerCompletion.SetResult(Authentication);
        var recovered = await RetryUntilAdmittedAsync(boundary);
        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
    }

    [Fact]
    public async Task Dispose_RetainedProvider_DefersInnerDisposalUntilPhysicalSettlement()
    {
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task)
        };
        var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        boundary.Dispose();

        Assert.Equal(0, inner.DisposeCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());

        providerCompletion.SetResult(Authentication);
        await WaitUntilAsync(() => inner.DisposeCount == 1, TimeSpan.FromSeconds(2));
        boundary.Dispose();
        Assert.Equal(1, inner.DisposeCount);
    }

    [Fact]
    public async Task SignAsync_HostileCounterListener_DoesNotCorruptRetainedOwnership()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal) &&
                (string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderDeadlines.Name,
                    StringComparison.Ordinal) ||
                 string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderAbandonments.Name,
                    StringComparison.Ordinal) ||
                 string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderAdmissionRejections.Name,
                    StringComparison.Ordinal)))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated hostile metric listener"));
        listener.Start();
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task)
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Equal(1, inner.AsyncSignCount);

        providerCompletion.SetResult(Authentication);
        var recovered = await RetryUntilAdmittedAsync(boundary);
        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
    }


    [Fact]
    public async Task SignAsync_CancellationCallbackDrain_RemainsConcurrencyBounded()
    {
        var measurements = new ConcurrentQueue<SigningMetricMeasurement>();
        using var listener = ListenForSigningMetrics(measurements);
        var baselineInUse = ReadGauge(
            listener,
            measurements,
            AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name);
        var baselineRetained = ReadGauge(
            listener,
            measurements,
            AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
            reason: "cancellation-drain");
        using var releaseCancellationCallback = new ManualResetEventSlim();
        var cancellationCallbackStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = cancellationToken =>
            {
                if (Interlocked.Increment(ref attempt) > 1)
                    return ValueTask.FromResult(Authentication);

                var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _ = cancellationToken.Register(() =>
                {
                    cancellationCallbackStarted.TrySetResult();
                    releaseCancellationCallback.Wait();
                });
                _ = Task.Run(async () =>
                {
                    await cancellationCallbackStarted.Task.ConfigureAwait(false);
                    providerCompletion.TrySetCanceled(cancellationToken);
                });
                return new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task);
            }
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromSeconds(1));

        try
        {
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
                () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
            await cancellationCallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(
                baselineInUse + 1,
                ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name));
            Assert.Equal(
                baselineRetained + 1,
                ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                    reason: "cancellation-drain"));
            await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
                () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
            Assert.Equal(1, inner.AsyncSignCount);
        }
        finally
        {
            releaseCancellationCallback.Set();
        }

        var recovered = await RetryUntilAdmittedAsync(boundary);
        Assert.Same(Authentication, recovered);
        Assert.Equal(2, inner.AsyncSignCount);
        await WaitUntilAsync(
            () => ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name) == baselineInUse &&
                ReadGauge(
                    listener,
                    measurements,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                    reason: "cancellation-drain") == baselineRetained,
            TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SignAsync_CallerCancellationDuringDeadlineSetup_DoesNotStartProvider()
    {
        using var callerCancellation = new CancellationTokenSource();
        var deadlineCallCount = 0;
        var cancelDuringSetup = 1;
        var inner = new StubAuthenticator();
        using var boundary = CreateBoundary(
            inner,
            delay: (duration, cancellationToken) =>
            {
                if (Interlocked.Increment(ref deadlineCallCount) == 2 &&
                    Interlocked.Exchange(ref cancelDuringSetup, 0) == 1)
                {
                    callerCancellation.Cancel();
                }

                return Task.Delay(duration, cancellationToken);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => boundary.SignAsync(
                "domain",
                new byte[] { 1 },
                callerCancellation.Token).AsTask());
        Assert.Equal(0, inner.AsyncSignCount);

        var authentication = await boundary.SignAsync(
            "domain",
            new byte[] { 2 },
            CancellationToken.None);
        Assert.Same(Authentication, authentication);
        Assert.Equal(1, inner.AsyncSignCount);
    }

    [Fact]
    public async Task SignAsync_DeadlineFactoryThrowsBeforeProviderStart_ReleasesAdmissionSlot()
    {
        var expected = new InvalidOperationException("simulated deadline factory failure");
        var failDeadlineSetup = true;
        var inner = new StubAuthenticator();
        using var boundary = CreateBoundary(
            inner,
            delay: (duration, cancellationToken) => failDeadlineSetup
                ? throw expected
                : Task.Delay(duration, cancellationToken));

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        Assert.Same(expected, actual);
        Assert.Equal(0, inner.AsyncSignCount);

        failDeadlineSetup = false;
        var authentication = await boundary.SignAsync(
            "domain",
            new byte[] { 2 },
            CancellationToken.None);
        Assert.Same(Authentication, authentication);
        Assert.Equal(1, inner.AsyncSignCount);
    }

    [Fact]
    public async Task SignAsync_UnrelatedOperationCancellation_IsNotMisclassifiedAsProviderDeadline()
    {
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = cancellationToken =>
                new ValueTask<DeveloperReceiptAuthentication>(
                    ThrowUnrelatedCancellationAfterBoundarySignalAsync(cancellationToken))
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(30),
            cancellationGrace: TimeSpan.FromMilliseconds(200));

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());

        Assert.Equal(CancellationToken.None, exception.CancellationToken);
    }

    [Fact]
    public async Task SignAsync_UnknownProviderFailure_IsNotMisclassifiedAsTransientUnavailable()
    {
        var expected = new TimeoutException("raw provider timeout");
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => ValueTask.FromException<DeveloperReceiptAuthentication>(expected)
        };
        using var boundary = CreateBoundary(inner);

        var actual = await Assert.ThrowsAsync<TimeoutException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());

        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task Verify_InFlightDuringDispose_DelaysInnerDisposalUntilCallReturns()
    {
        using var verifyEntered = new ManualResetEventSlim();
        using var releaseVerify = new ManualResetEventSlim();
        var inner = new StubAuthenticator
        {
            VerifyHandler = () =>
            {
                verifyEntered.Set();
                releaseVerify.Wait();
                return true;
            }
        };
        var boundary = CreateBoundary(inner);
        var verification = Task.Run(() => boundary.Verify(
            "domain",
            Authentication,
            new byte[] { 1 }));

        try
        {
            Assert.True(verifyEntered.Wait(TimeSpan.FromSeconds(2)));
            boundary.Dispose();
            Assert.Equal(0, inner.DisposeCount);
        }
        finally
        {
            releaseVerify.Set();
        }

        Assert.True(await verification);
        await WaitUntilAsync(() => inner.DisposeCount == 1, TimeSpan.FromSeconds(2));
        Assert.Throws<ObjectDisposedException>(() => boundary.Verify(
            "domain",
            Authentication,
            new byte[] { 2 }));
    }


    [Fact]
    public async Task RuntimeStatus_OrdinaryInFlightConcurrency_DoesNotDrainReadiness()
    {
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCompletions = new[]
        {
            new TaskCompletionSource<DeveloperReceiptAuthentication>(
                TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<DeveloperReceiptAuthentication>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var attempt = 0;
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                var index = Interlocked.Increment(ref attempt) - 1;
                if (index == providerCompletions.Length - 1)
                    providerStarted.TrySetResult();
                return new ValueTask<DeveloperReceiptAuthentication>(providerCompletions[index].Task);
            }
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromSeconds(2),
            maximumConcurrency: 2);

        var first = boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask();
        var second = boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask();
        await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(boundary.CanSign);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            boundary.GetRuntimeStatus().Condition);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 3 }, CancellationToken.None).AsTask());

        providerCompletions[0].SetResult(Authentication);
        providerCompletions[1].SetResult(Authentication);
        Assert.Same(Authentication, await first);
        Assert.Same(Authentication, await second);
    }

    [Fact]
    public async Task RuntimeStatus_RetainedSaturationDrainsAndResaturationRestartsMonotonicRecovery()
    {
        var measurements = new ConcurrentQueue<SigningMetricMeasurement>();
        using var listener = ListenForSigningMetrics(measurements);
        var timeProvider = new ManualTimestampTimeProvider();
        var providerCompletions = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource<DeveloperReceiptAuthentication>(
                TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var providerStarts = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var attempt = 0;
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ =>
            {
                var index = Interlocked.Increment(ref attempt) - 1;
                if (index >= providerCompletions.Length)
                    return ValueTask.FromResult(Authentication);
                providerStarts[index].TrySetResult();
                return new ValueTask<DeveloperReceiptAuthentication>(providerCompletions[index].Task);
            }
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40),
            delay: static (duration, cancellationToken) => Task.Delay(duration, cancellationToken),
            maximumConcurrency: 2,
            capacityRecoveryStability: TimeSpan.FromSeconds(30),
            timeProvider: timeProvider);

        var first = boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask();
        var second = boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask();
        await Task.WhenAll(
            providerStarts[0].Task.WaitAsync(TimeSpan.FromSeconds(2)),
            providerStarts[1].Task.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => first);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => second);

        Assert.False(boundary.CanSign);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated,
            boundary.GetRuntimeStatus().Condition);

        providerCompletions[0].SetResult(Authentication);
        await WaitUntilAsync(
            () => boundary.GetRuntimeStatus().Condition is
                DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering,
            TimeSpan.FromSeconds(2));
        Assert.True(boundary.CanSign);

        timeProvider.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering,
            boundary.GetRuntimeStatus().Condition);

        var third = boundary.SignAsync("domain", new byte[] { 3 }, CancellationToken.None).AsTask();
        await providerStarts[2].Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() => third);
        Assert.False(boundary.CanSign);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated,
            boundary.GetRuntimeStatus().Condition);

        providerCompletions[2].SetResult(Authentication);
        await WaitUntilAsync(
            () => boundary.GetRuntimeStatus().Condition is
                DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering,
            TimeSpan.FromSeconds(2));
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering,
            boundary.GetRuntimeStatus().Condition);
        Assert.True(boundary.CanSign);

        timeProvider.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            boundary.GetRuntimeStatus().Condition);

        Assert.Equal(
            2,
            measurements.Count(measurement =>
                string.Equals(
                    measurement.InstrumentName,
                    AgentDiagnostics.DeveloperReceiptSigningProviderCapacityTransitions.Name,
                    StringComparison.Ordinal) &&
                string.Equals(measurement.State, "saturated", StringComparison.Ordinal) &&
                measurement.TagCount == 1));
        Assert.Equal(
            2,
            measurements.Count(measurement =>
                string.Equals(
                    measurement.InstrumentName,
                    AgentDiagnostics.DeveloperReceiptSigningProviderCapacityTransitions.Name,
                    StringComparison.Ordinal) &&
                string.Equals(measurement.State, "recovering", StringComparison.Ordinal) &&
                measurement.TagCount == 1));
        Assert.Single(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderCapacityTransitions.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.State, "ready", StringComparison.Ordinal) &&
            measurement.TagCount == 1);

        providerCompletions[1].SetResult(Authentication);
        var recovered = await RetryUntilAdmittedAsync(boundary);
        Assert.Same(Authentication, recovered);
    }

    [Fact]
    public async Task RuntimeStatus_SlotReleaseFailureLatchesCapacityUnavailable()
    {
        var measurements = new ConcurrentQueue<SigningMetricMeasurement>();
        using var listener = ListenForSigningMetrics(measurements);
        var providerCompletion = new TaskCompletionSource<DeveloperReceiptAuthentication>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new StubAuthenticator
        {
            SignAsyncHandler = _ => new ValueTask<DeveloperReceiptAuthentication>(providerCompletion.Task)
        };
        using var boundary = CreateBoundary(
            inner,
            signTimeout: TimeSpan.FromMilliseconds(40),
            cancellationGrace: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 1 }, CancellationToken.None).AsTask());
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated,
            boundary.GetRuntimeStatus().Condition);

        var slots = (SemaphoreSlim)typeof(BoundedDeveloperReceiptAuthenticator)
            .GetField("_slots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(boundary)!;
        slots.Release();
        providerCompletion.SetResult(Authentication);

        await WaitUntilAsync(
            () => measurements.Any(measurement =>
                string.Equals(
                    measurement.InstrumentName,
                    AgentDiagnostics.DeveloperReceiptSigningProviderCapacityInvariantFailures.Name,
                    StringComparison.Ordinal)),
            TimeSpan.FromSeconds(2));

        Assert.False(boundary.CanSign);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated,
            boundary.GetRuntimeStatus().Condition);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(
            () => boundary.SignAsync("domain", new byte[] { 2 }, CancellationToken.None).AsTask());
        Assert.Single(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderCapacityInvariantFailures.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.Reason, "slot-release-failed", StringComparison.Ordinal) &&
            measurement.TagCount == 1);
        Assert.Contains(measurements, measurement =>
            string.Equals(
                measurement.InstrumentName,
                AgentDiagnostics.DeveloperReceiptSigningProviderAdmissionRejections.Name,
                StringComparison.Ordinal) &&
            string.Equals(measurement.Reason, "capacity-invariant-failure", StringComparison.Ordinal) &&
            measurement.TagCount == 1);
        Assert.Equal(1, inner.AsyncSignCount);
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(1, 1, 0, 1)]
    [InlineData(1, 1, 1, 0)]
    public void Constructor_InvalidBoundary_RejectsConfiguration(
        int signTimeoutMilliseconds,
        int cancellationGraceMilliseconds,
        int maximumConcurrency,
        int capacityRecoveryStabilityMilliseconds)
    {
        var inner = new StubAuthenticator();

        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedDeveloperReceiptAuthenticator(
            inner,
            TimeSpan.FromMilliseconds(signTimeoutMilliseconds),
            TimeSpan.FromMilliseconds(cancellationGraceMilliseconds),
            maximumConcurrency,
            TimeSpan.FromMilliseconds(capacityRecoveryStabilityMilliseconds),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance));
    }

    private static BoundedDeveloperReceiptAuthenticator CreateBoundary(
        StubAuthenticator inner,
        TimeSpan? signTimeout = null,
        TimeSpan? cancellationGrace = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maximumConcurrency = 1,
        TimeSpan? capacityRecoveryStability = null,
        TimeProvider? timeProvider = null) =>
        new(
            inner,
            signTimeout ?? TimeSpan.FromSeconds(2),
            cancellationGrace ?? TimeSpan.FromMilliseconds(100),
            maximumConcurrency,
            capacityRecoveryStability ?? TimeSpan.FromSeconds(30),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance,
            delay,
            timeProvider);

    private static async Task<DeveloperReceiptAuthentication> RetryUntilAdmittedAsync(
        BoundedDeveloperReceiptAuthenticator boundary)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (true)
        {
            try
            {
                return await boundary.SignAsync(
                    "domain",
                    new byte[] { 3 },
                    CancellationToken.None);
            }
            catch (DeveloperReceiptAuthenticationProviderUnavailableException)
                when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
        }
    }

    private static async Task<DeveloperReceiptAuthentication>
        ThrowUnrelatedCancellationAfterBoundarySignalAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(
                "Provider raised an unrelated cancellation.",
                CancellationToken.None);
        }

        throw new InvalidOperationException("The provider cancellation wait unexpectedly completed.");
    }

    private static async Task<DeveloperReceiptAuthentication> WaitForCancellationAsync(
        CancellationToken cancellationToken,
        TaskCompletionSource cancellationObserved)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The provider cancellation wait unexpectedly completed.");
        }
        catch (OperationCanceledException)
        {
            cancellationObserved.TrySetResult();
            throw;
        }
    }


    private static MeterListener ListenForSigningMetrics(
        ConcurrentQueue<SigningMetricMeasurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (!string.Equals(instrument.Meter.Name, AgentDiagnostics.SourceName, StringComparison.Ordinal))
                return;

            if (string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderDeadlines.Name,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderAbandonments.Name,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderAdmissionRejections.Name,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderCapacityTransitions.Name,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderCapacityInvariantFailures.Name,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsInUse.Name,
                    StringComparison.Ordinal) ||
                string.Equals(
                    instrument.Name,
                    AgentDiagnostics.DeveloperReceiptSigningProviderSlotsAbandonedRetained.Name,
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? outcome = null;
            string? reason = null;
            string? state = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, "outcome", StringComparison.Ordinal))
                    outcome = tag.Value as string;
                else if (string.Equals(tag.Key, "reason", StringComparison.Ordinal))
                    reason = tag.Value as string;
                else if (string.Equals(tag.Key, "state", StringComparison.Ordinal))
                    state = tag.Value as string;
            }

            measurements.Enqueue(new SigningMetricMeasurement(
                instrument.Name,
                value,
                outcome,
                reason,
                state,
                tags.Length));
        });
        listener.Start();
        return listener;
    }

    private static long ReadGauge(
        MeterListener listener,
        ConcurrentQueue<SigningMetricMeasurement> measurements,
        string instrumentName,
        string? reason = null)
    {
        listener.RecordObservableInstruments();
        return measurements
            .LastOrDefault(measurement =>
                string.Equals(measurement.InstrumentName, instrumentName, StringComparison.Ordinal) &&
                string.Equals(measurement.Reason, reason, StringComparison.Ordinal))
            ?.Value ?? 0;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = DateTimeOffset.UtcNow;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow - started >= timeout)
                throw new TimeoutException("Condition was not reached before the test timeout.");
            await Task.Delay(10);
        }
    }

    private sealed record SigningMetricMeasurement(
        string InstrumentName,
        long Value,
        string? Outcome,
        string? Reason,
        string? State,
        int TagCount);

    private sealed class ManualTimestampTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref timestamp);

        public override DateTimeOffset GetUtcNow() =>
            DeveloperReceiptAuthenticationTestFixture.NowUtc.AddTicks(GetTimestamp());

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref timestamp, duration.Ticks);
    }

    private sealed class StubAuthenticator : IDeveloperReceiptAuthenticator, IDisposable
    {
        private int _asyncSignCount;
        private int _syncSignCount;
        private int _disposeCount;

        public Func<CancellationToken, ValueTask<DeveloperReceiptAuthentication>> SignAsyncHandler { get; set; } =
            _ => ValueTask.FromResult(Authentication);

        public Func<bool> VerifyHandler { get; set; } = static () => true;

        public int AsyncSignCount => Volatile.Read(ref _asyncSignCount);

        public int SyncSignCount => Volatile.Read(ref _syncSignCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public bool CanSign => true;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready);

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject)
        {
            Interlocked.Increment(ref _syncSignCount);
            return Authentication;
        }

        public ValueTask<DeveloperReceiptAuthentication> SignAsync(
            string receiptDomain,
            ReadOnlyMemory<byte> receiptSubject,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asyncSignCount);
            return SignAsyncHandler(cancellationToken);
        }

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => VerifyHandler();

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }
}
