using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class WorkerExecutionAdmissionGateTests
{
    [Theory]
    [InlineData(DockerDaemonProbeStatus.Verified, true, "docker-daemon-verified")]
    [InlineData(DockerDaemonProbeStatus.Unverified, true, "docker-daemon-unpinned")]
    [InlineData(DockerDaemonProbeStatus.IdentityMismatch, false, "docker-daemon-identity-mismatch")]
    [InlineData(DockerDaemonProbeStatus.Unavailable, false, "docker-daemon-unavailable")]
    [InlineData(DockerDaemonProbeStatus.TimedOut, false, "docker-daemon-probe-timeout")]
    [InlineData(DockerDaemonProbeStatus.InvalidResponse, false, "docker-daemon-invalid-response")]
    [InlineData(DockerDaemonProbeStatus.InvalidConfiguration, false, "docker-daemon-invalid-configuration")]
    [InlineData(DockerDaemonProbeStatus.UnsupportedResourceLimits, false, "docker-daemon-resource-limits-unsupported")]
    public async Task CheckAsync_MapsProbeStatusToBoundedDecision(
        DockerDaemonProbeStatus status,
        bool expectedCanAcceptWork,
        string expectedReasonCode)
    {
        var gate = new DockerWorkerExecutionAdmissionGate(
            new StubProbe(new DockerDaemonProbeResult(status)),
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);

        var decision = await gate.CheckAsync();

        Assert.Equal(expectedCanAcceptWork, decision.CanAcceptWork);
        Assert.Equal(expectedReasonCode, decision.ReasonCode);
        Assert.Equal(
            expectedCanAcceptWork ? TimeSpan.Zero : DockerWorkerExecutionAdmissionGate.DeniedRetryDelay,
            decision.RetryAfter);
    }

    [Fact]
    public async Task CheckAsync_CachesAndSingleFlightsConcurrentProbes()
    {
        var probe = new BlockingProbe(new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = new DockerWorkerExecutionAdmissionGate(
            probe,
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);

        var checks = Enumerable.Range(0, 32)
            .Select(_ => gate.CheckAsync())
            .ToArray();
        await probe.FirstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, probe.ProbeCount);
        probe.Release();
        var decisions = await Task.WhenAll(checks).WaitAsync(TimeSpan.FromSeconds(2));
        var cachedDecision = await gate.CheckAsync();

        Assert.All(decisions, decision => Assert.True(decision.CanAcceptWork));
        Assert.True(cachedDecision.CanAcceptWork);
        Assert.Equal(1, probe.ProbeCount);
    }

    [Fact]
    public async Task CheckAsync_RefreshJitterShortensDockerCacheWithoutWeakeningFiveSecondBound()
    {
        var clock = new ManualTimeProvider();
        var probe = new MutableCountingProbe(DockerDaemonProbeStatus.Verified);
        var gate = new DockerWorkerExecutionAdmissionGate(
            probe,
            clock,
            new WorkerAdmissionRefreshDelay(0.2, () => 1),
            NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);

        var first = await gate.CheckAsync();
        probe.Status = DockerDaemonProbeStatus.IdentityMismatch;
        clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
        var stillCached = await gate.CheckAsync();
        clock.Advance(TimeSpan.FromTicks(1));
        var refreshed = await gate.CheckAsync();

        Assert.True(first.CanAcceptWork);
        Assert.True(stillCached.CanAcceptWork);
        Assert.False(refreshed.CanAcceptWork);
        Assert.Equal("docker-daemon-identity-mismatch", refreshed.ReasonCode);
        Assert.Equal(2, probe.ProbeCount);
    }

    [Fact]
    public async Task CheckAsync_HostileRefreshMetricListenerDoesNotChangeDockerDecisionOrCache()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == "coding_agent.worker.runtime_admission.refresh_delay")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated admission refresh metric listener failure"));
        listener.Start();
        var probe = new MutableCountingProbe(DockerDaemonProbeStatus.Verified);
        var gate = new DockerWorkerExecutionAdmissionGate(
            probe,
            new ManualTimeProvider(),
            new WorkerAdmissionRefreshDelay(0.2, () => 0.5),
            NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);

        var first = await gate.CheckAsync();
        var cached = await gate.CheckAsync();

        Assert.True(first.CanAcceptWork);
        Assert.Equal(first, cached);
        Assert.Equal(1, probe.ProbeCount);
    }

    [Fact]
    public async Task CheckAsync_UnexpectedFailureFailsClosedWithoutLoggingProbePayload()
    {
        const string sensitivePayload = "DOCKER_HOST=tcp://secret.example:2376 actual-daemon-secret";
        var logger = new CapturingLogger<DockerWorkerExecutionAdmissionGate>();
        var gate = new DockerWorkerExecutionAdmissionGate(
            new ThrowingProbe(new InvalidOperationException(sensitivePayload)),
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            logger);

        var decision = await gate.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal("docker-daemon-unavailable", decision.ReasonCode);
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains(sensitivePayload, StringComparison.Ordinal) ||
            message.Contains("secret.example", StringComparison.Ordinal) ||
            message.Contains("actual-daemon-secret", StringComparison.Ordinal));
        Assert.All(logger.Exceptions, exception => Assert.Null(exception));
    }

    [Fact]
    public async Task CheckAsync_HostileLoggerDoesNotChangeUnavailableDecisionOrCache()
    {
        var gate = new DockerWorkerExecutionAdmissionGate(
            new ThrowingProbe(new InvalidOperationException("sensitive probe payload")),
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            new ThrowingLogger<DockerWorkerExecutionAdmissionGate>());

        var first = await gate.CheckAsync();
        var cached = await gate.CheckAsync();

        Assert.False(first.CanAcceptWork);
        Assert.Equal("docker-daemon-unavailable", first.ReasonCode);
        Assert.Equal(first, cached);
    }

    [Fact]
    public async Task CheckAsync_ConcurrentCallerCancellationDoesNotAbortSharedProbeOrCauseReprobe()
    {
        using var cancellation = new CancellationTokenSource();
        var probe = new BlockingProbe(new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = new DockerWorkerExecutionAdmissionGate(
            probe,
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);
        var cancelledChecks = Enumerable.Range(0, 32)
            .Select(_ => gate.CheckAsync(cancellation.Token))
            .ToArray();

        await probe.FirstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var survivingCheck = gate.CheckAsync(CancellationToken.None);
        cancellation.Cancel();
        foreach (var cancelledCheck in cancelledChecks)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCheck);
        probe.Release();

        var decision = await survivingCheck.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(decision.CanAcceptWork);
        Assert.Equal(1, probe.ProbeCount);
    }

    [Fact]
    public async Task CheckAsync_SynchronousProbeStartupIsIsolatedAndRemainsSingleFlight()
    {
        using var cancellation = new CancellationTokenSource();
        var probe = new SynchronouslyBlockingProbe(
            new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = new DockerWorkerExecutionAdmissionGate(
            probe,
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);

        var cancelledCheck = gate.CheckAsync(cancellation.Token);
        await probe.FirstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var survivingCheck = gate.CheckAsync(CancellationToken.None);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCheck);
        probe.Release.TrySetResult();

        var decision = await survivingCheck.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(decision.CanAcceptWork);
        Assert.Equal(1, probe.ProbeCount);
    }

    [Fact]
    public void FailClosedIfInvalid_RejectsMalformedDecisionsWithBoundedDenial()
    {
        WorkerExecutionAdmissionDecision?[] malformed =
        [
            null,
            new(true, "", TimeSpan.Zero),
            new(true, "UPPERCASE", TimeSpan.Zero),
            new(true, "bad_reason", TimeSpan.Zero),
            new(true, "bad--reason", TimeSpan.Zero),
            new(true, new string('a', WorkerExecutionAdmissionDecision.MaximumReasonCodeLength + 1), TimeSpan.Zero),
            new(true, "accepted-with-delay", TimeSpan.FromSeconds(1)),
            new(false, "denied-without-delay", TimeSpan.Zero),
            new(false, "denied-with-negative-delay", TimeSpan.FromSeconds(-1)),
            new(false, "denied-with-excessive-delay", WorkerExecutionAdmissionDecision.MaximumRetryAfter + TimeSpan.FromTicks(1))
        ];

        foreach (var candidate in malformed)
        {
            var decision = WorkerExecutionAdmissionDecision.FailClosedIfInvalid(candidate);

            Assert.False(decision.CanAcceptWork);
            Assert.Equal(WorkerExecutionAdmissionDecision.InvalidDecisionReasonCode, decision.ReasonCode);
            Assert.Equal(WorkerExecutionAdmissionDecision.InvalidDecisionRetryAfter, decision.RetryAfter);
        }
    }

    [Fact]
    public void FailClosedIfInvalid_PreservesValidAcceptedAndDeniedDecisions()
    {
        var accepted = WorkerExecutionAdmissionDecision.Accepted("custom-gate-verified-2");
        var denied = WorkerExecutionAdmissionDecision.Denied(
            "custom-gate-unavailable-2",
            WorkerExecutionAdmissionDecision.MaximumRetryAfter);

        Assert.Same(accepted, WorkerExecutionAdmissionDecision.FailClosedIfInvalid(accepted));
        Assert.Same(denied, WorkerExecutionAdmissionDecision.FailClosedIfInvalid(denied));
    }

    [Fact]
    public async Task CompositeGate_InvalidDecisionFailsClosedAndShortCircuitsLaterGate()
    {
        var malformed = new StaticAdmissionGate(null);
        var later = new StaticAdmissionGate(
            WorkerExecutionAdmissionDecision.Accepted("later-gate-verified"));
        var composite = new CompositeWorkerExecutionAdmissionGate(malformed, later);

        var decision = await composite.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal(WorkerExecutionAdmissionDecision.InvalidDecisionReasonCode, decision.ReasonCode);
        Assert.Equal(WorkerExecutionAdmissionDecision.InvalidDecisionRetryAfter, decision.RetryAfter);
        Assert.Equal(1, malformed.CheckCount);
        Assert.Equal(0, later.CheckCount);
    }

    [Fact]
    public void CompositeGate_DuplicateInstanceFailsDuringConstruction()
    {
        var gate = new StaticAdmissionGate(
            WorkerExecutionAdmissionDecision.Accepted("duplicate-gate-verified"));

        var error = Assert.Throws<ArgumentException>(() =>
            new CompositeWorkerExecutionAdmissionGate(gate, gate));

        Assert.Contains("Duplicate worker execution admission gate instances", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BoundedGate_TimesOutAndSignalsCooperativeCancellation()
    {
        var inner = new CooperativeBlockingAdmissionGate();
        var gate = CreateBoundedGate(inner, TimeSpan.FromMilliseconds(50));

        var decision = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(decision.CanAcceptWork);
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode, decision.ReasonCode);
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutRetryAfter, decision.RetryAfter);
        await inner.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, inner.CheckCount);
    }

    [Fact]
    public async Task BoundedGate_IgnoredCancellationStaysSingleFlightAndLateAcceptanceIsDiscarded()
    {
        var inner = new LateAcceptingAdmissionGate();
        var gate = CreateBoundedGate(inner, TimeSpan.FromMilliseconds(50));

        var timedOut = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var repeated = await gate.CheckAsync().WaitAsync(TimeSpan.FromMilliseconds(250));

        Assert.False(timedOut.CanAcceptWork);
        Assert.False(repeated.CanAcceptWork);
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode, repeated.ReasonCode);
        Assert.Equal(1, inner.CheckCount);

        inner.ReleaseFirst();
        await inner.FirstCheckCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        WorkerExecutionAdmissionDecision recovered;
        do
        {
            await Task.Yield();
            recovered = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        while (!recovered.CanAcceptWork && inner.CheckCount == 1);

        Assert.True(recovered.CanAcceptWork);
        Assert.Equal("recovered-gate-verified", recovered.ReasonCode);
        Assert.Equal(2, inner.CheckCount);
    }

    [Fact]
    public async Task BoundedGate_CallerCancellationWinsBeforeDeadline()
    {
        var inner = new LateAcceptingAdmissionGate();
        var gate = CreateBoundedGate(inner, TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();

        var check = gate.CheckAsync(cancellation.Token);
        await inner.FirstCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.Equal(1, inner.CheckCount);
        inner.ReleaseFirst();
        await inner.FirstCheckCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task BoundedGate_ObservesLateFaultAndCanRecoverWithoutParallelCalls()
    {
        var inner = new LateFaultingAdmissionGate();
        var gate = CreateBoundedGate(inner, TimeSpan.FromMilliseconds(50));

        var timedOut = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var repeated = await gate.CheckAsync().WaitAsync(TimeSpan.FromMilliseconds(250));
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode, timedOut.ReasonCode);
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode, repeated.ReasonCode);
        Assert.Equal(1, inner.CheckCount);

        inner.ReleaseFirst();
        await inner.FirstCheckCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        WorkerExecutionAdmissionDecision recovered;
        do
        {
            await Task.Yield();
            recovered = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        while (!recovered.CanAcceptWork && inner.CheckCount == 1);

        Assert.True(recovered.CanAcceptWork);
        Assert.Equal(2, inner.CheckCount);
    }

    [Fact]
    public async Task BoundedGate_SynchronousProviderStartupCannotBlockDeadline()
    {
        var inner = new SynchronouslyBlockingAdmissionGate();
        var gate = CreateBoundedGate(inner, TimeSpan.FromMilliseconds(50));

        var decision = await gate.CheckAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(decision.CanAcceptWork);
        Assert.Equal(BoundedWorkerExecutionAdmissionGate.TimeoutReasonCode, decision.ReasonCode);
        Assert.Equal(1, inner.CheckCount);
        inner.Release();
        await inner.CheckCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static BoundedWorkerExecutionAdmissionGate CreateBoundedGate(
        IWorkerExecutionAdmissionGate inner,
        TimeSpan timeout) =>
        new(
            inner,
            timeout,
            TimeProvider.System,
            NullLogger<BoundedWorkerExecutionAdmissionGate>.Instance);

    [Theory]
    [InlineData("docker-daemon-identity-mismatch", "docker-daemon-identity-mismatch")]
    [InlineData("docker-daemon-probe-timeout", "docker-daemon-probe-timeout")]
    [InlineData("docker-daemon-invalid-response", "docker-daemon-invalid-response")]
    [InlineData("docker-daemon-invalid-configuration", "docker-daemon-invalid-configuration")]
    [InlineData("docker-daemon-unavailable", "docker-daemon-unavailable")]
    [InlineData("deployment-route-target-mismatch", "deployment-route-target-mismatch")]
    [InlineData("deployment-route-target-unavailable", "deployment-route-target-unavailable")]
    [InlineData("developer-receipt-authentication-expiring", "developer-receipt-authentication-expiring")]
    [InlineData("developer-receipt-authentication-not-yet-valid", "developer-receipt-authentication-not-yet-valid")]
    [InlineData("developer-receipt-authentication-expired", "developer-receipt-authentication-expired")]
    [InlineData("developer-receipt-authentication-signing-key-inactive", "developer-receipt-authentication-signing-key-inactive")]
    [InlineData("developer-receipt-authentication-unavailable", "developer-receipt-authentication-unavailable")]
    [InlineData("runtime-gate-unavailable", "runtime-gate-unavailable")]
    [InlineData("runtime-gate-invalid-decision", "runtime-gate-invalid-decision")]
    [InlineData("runtime-gate-timeout", "runtime-gate-timeout")]
    [InlineData("tenant-secret-dynamic-reason", "runtime-gate-denied")]
    [InlineData("", "runtime-gate-denied")]
    [InlineData(null, "runtime-gate-denied")]
    public void NormalizeWorkerAdmissionReason_BoundsMetricCardinality(
        string? reasonCode,
        string expected)
    {
        Assert.Equal(expected, AgentJobManager.NormalizeWorkerAdmissionReason(reasonCode));
    }

    [Fact]
    public void NormalizeDurableClaimFailureReason_BoundsMetricCardinality()
    {
        Assert.Equal(
            "fencing-token-exhausted",
            AgentJobManager.NormalizeDurableClaimFailureReason(
                new AgentJobFencingTokenExhaustedException()));
        Assert.Equal(
            "claim-failed",
            AgentJobManager.NormalizeDurableClaimFailureReason(
                new InvalidOperationException($"tenant-specific-{Guid.NewGuid():N}")));
    }

    [Fact]
    public async Task AgentJobManager_MalformedAcceptedDecisionFailsClosedBeforeClaims()
    {
        var gate = new StaticAdmissionGate(
            new WorkerExecutionAdmissionDecision(
                CanAcceptWork: true,
                ReasonCode: "malformed-accepted-decision",
                RetryAfter: TimeSpan.FromSeconds(1)));
        var store = new CountingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(
            services,
            store,
            gate,
            "malformed-admission-decision-test");

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await gate.FirstCheckObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(100);

            Assert.Equal(0, store.RunClaimCount);
            Assert.Equal(0, store.DecisionClaimCount);
            Assert.NotNull(manager.ExecuteTask);
            Assert.False(manager.ExecuteTask.IsCompleted);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AgentJobManager_DeniedGatePreventsClaimsAndRecoveryEnablesThem()
    {
        var gate = new MutableAdmissionGate(TimeSpan.FromMilliseconds(20));
        var store = new CountingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(services, store, gate, "admission-recovery-test");

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await gate.TwoDeniedChecksObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(100);

            Assert.Equal(0, store.RunClaimCount);
            Assert.Equal(0, store.DecisionClaimCount);

            gate.Allow();
            await Task.WhenAll(
                store.FirstRunClaimObserved.Task,
                store.FirstDecisionClaimObserved.Task).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(store.RunClaimCount > 0);
            Assert.True(store.DecisionClaimCount > 0);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AgentJobManager_BoundedTimeoutPreventsClaimsStopsPromptlyAndRecoversAfterSettlement()
    {
        var innerGate = new LateAcceptingAdmissionGate();
        var gate = new BoundedWorkerExecutionAdmissionGate(
            innerGate,
            TimeSpan.FromMilliseconds(40),
            TimeProvider.System,
            NullLogger<BoundedWorkerExecutionAdmissionGate>.Instance);
        var store = new CountingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();

        using (var timedOutManager = CreateDurableWorkerManager(
            services,
            store,
            gate,
            "bounded-admission-timeout-test"))
        {
            await timedOutManager.StartAsync(CancellationToken.None);
            await innerGate.FirstCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(150);

            Assert.Equal(0, store.RunClaimCount);
            Assert.Equal(0, store.DecisionClaimCount);
            await timedOutManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
        }

        innerGate.ReleaseFirst();
        await innerGate.FirstCheckCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        using var recoveryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        WorkerExecutionAdmissionDecision recoveredDecision;
        do
        {
            await Task.Delay(10, recoveryDeadline.Token);
            recoveredDecision = await gate.CheckAsync(recoveryDeadline.Token);
        }
        while (!recoveredDecision.CanAcceptWork);

        using var recoveredManager = CreateDurableWorkerManager(
            services,
            store,
            gate,
            "bounded-admission-recovery-test");
        await recoveredManager.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAll(
                store.FirstRunClaimObserved.Task,
                store.FirstDecisionClaimObserved.Task).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(innerGate.CheckCount >= 2);
            Assert.True(store.RunClaimCount > 0);
            Assert.True(store.DecisionClaimCount > 0);
        }
        finally
        {
            await recoveredManager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
        }
    }
    [Fact]
    public async Task AgentJobManager_AdmissionRetryMetricUsesConfiguredPositiveJitterBounds()
    {
        var firstDelay = new TaskCompletionSource<double>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == AgentDiagnostics.WorkerRuntimeAdmissionRetryDelayMilliseconds.Name)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, _, _) =>
            firstDelay.TrySetResult(measurement));
        listener.Start();
        var gate = new MutableAdmissionGate(TimeSpan.FromMilliseconds(100));
        var store = new CountingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(
            services,
            store,
            gate,
            "admission-jitter-metric-test",
            workerAdmissionRetryJitterRatio: 0.2);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            var measurement = await firstDelay.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.InRange(measurement, 100, 120);
            Assert.Equal(0, store.RunClaimCount);
            Assert.Equal(0, store.DecisionClaimCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AgentJobManager_HostileAdmissionMetricListenerDoesNotStopClaimRecovery()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    "coding_agent.worker.runtime_admission.denied" or
                    "coding_agent.worker.runtime_admission.retry_delay")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated worker admission counter listener failure"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated worker admission histogram listener failure"));
        listener.Start();
        var gate = new MutableAdmissionGate(TimeSpan.FromMilliseconds(20));
        var store = new CountingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(
            services,
            store,
            gate,
            "admission-hostile-metric-listener-test");

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await gate.TwoDeniedChecksObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, store.RunClaimCount);
            Assert.Equal(0, store.DecisionClaimCount);

            gate.Allow();
            await Task.WhenAll(
                store.FirstRunClaimObserved.Task,
                store.FirstDecisionClaimObserved.Task).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(store.RunClaimCount > 0);
            Assert.True(store.DecisionClaimCount > 0);
            Assert.NotNull(manager.ExecuteTask);
            Assert.False(manager.ExecuteTask.IsFaulted);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AgentJobManager_DurableClaimMetricsUseBoundedFailureReasons()
    {
        var measurements = new ConcurrentQueue<(string Instrument, string? WorkerKind, string? Reason)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    "coding_agent.durable_claim.errors" or
                    "coding_agent.durable_claim.backoff")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var (workerKind, reason) = ReadClaimMetricTags(tags);
            measurements.Enqueue((instrument.Name, workerKind, reason));
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            var (workerKind, reason) = ReadClaimMetricTags(tags);
            measurements.Enqueue((instrument.Name, workerKind, reason));
        });
        listener.Start();
        var store = new RecoveringClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(
            services,
            store,
            TestAdmissionGates.OpenWorker,
            "claim-reason-observability-test");

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAll(
                store.RunClaimRecovered.Task,
                store.DecisionClaimRecovered.Task).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Contains(
                measurements,
                measurement => measurement is
                {
                    Instrument: "coding_agent.durable_claim.errors",
                    WorkerKind: "run",
                    Reason: "fencing-token-exhausted"
                });
            Assert.Contains(
                measurements,
                measurement => measurement is
                {
                    Instrument: "coding_agent.durable_claim.backoff",
                    WorkerKind: "run",
                    Reason: "fencing-token-exhausted"
                });
            Assert.Contains(
                measurements,
                measurement => measurement is
                {
                    Instrument: "coding_agent.durable_claim.errors",
                    WorkerKind: "decision",
                    Reason: "claim-failed"
                });
            Assert.Contains(
                measurements,
                measurement => measurement is
                {
                    Instrument: "coding_agent.durable_claim.backoff",
                    WorkerKind: "decision",
                    Reason: "claim-failed"
                });
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AgentJobManager_HostileClaimObservabilityDoesNotStopBackoffRecovery()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    "coding_agent.durable_claim.errors" or
                    "coding_agent.durable_claim.backoff")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated claim counter listener failure"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated claim histogram listener failure"));
        listener.Start();
        var store = new RecoveringClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(
            services,
            store,
            TestAdmissionGates.OpenWorker,
            "claim-hostile-observability-test");

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAll(
                store.RunClaimRecovered.Task,
                store.DecisionClaimRecovered.Task).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(store.RunClaimAttempts >= 2);
            Assert.True(store.DecisionClaimAttempts >= 2);
            Assert.NotNull(manager.ExecuteTask);
            Assert.False(manager.ExecuteTask.IsFaulted);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AgentJobManager_StopAsyncCancelsLongAdmissionRetry()
    {
        var gate = new MutableAdmissionGate(TimeSpan.FromMinutes(5));
        var store = new CountingClaimStore();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(services, store, gate, "admission-cancellation-test");

        await manager.StartAsync(CancellationToken.None);
        await gate.FirstDeniedCheckObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, store.RunClaimCount);
        Assert.Equal(0, store.DecisionClaimCount);
    }

    [Fact]
    public async Task AgentJobManager_ApplicationStoppingCancelsLongAdmissionRetryBeforeStopAsync()
    {
        var gate = new MutableAdmissionGate(TimeSpan.FromMinutes(5));
        var store = new CountingClaimStore();
        using var lifetime = new TestHostApplicationLifetime();
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var manager = CreateDurableWorkerManager(
            services,
            store,
            gate,
            "application-stopping-admission-cancellation-test",
            lifetime);

        await manager.StartAsync(CancellationToken.None);
        try
        {
            await gate.FirstDeniedCheckObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

            lifetime.StopApplication();

            Assert.NotNull(manager.ExecuteTask);
            await manager.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, store.RunClaimCount);
            Assert.Equal(0, store.DecisionClaimCount);
        }
        finally
        {
            await manager.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    private static (string? WorkerKind, string? Reason) ReadClaimMetricTags(
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string? workerKind = null;
        string? reason = null;
        foreach (var tag in tags)
        {
            if (tag.Key == "worker.kind")
                workerKind = tag.Value as string;
            else if (tag.Key == "reason")
                reason = tag.Value as string;
        }

        return (workerKind, reason);
    }

    private static AgentJobManager CreateDurableWorkerManager(
        ServiceProvider services,
        IAgentJobStore store,
        IWorkerExecutionAdmissionGate gate,
        string workerId,
        IHostApplicationLifetime? applicationLifetime = null,
        double workerAdmissionRetryJitterRatio = 0) =>
        new(
            services.GetRequiredService<IServiceScopeFactory>(),
            store,
            NullLogger<AgentJobManager>.Instance,
            new AgentJobOptions
            {
                MaxConcurrentJobs = 1,
                MaxQueueDepth = 10,
                MaxEventsPerJob = 100,
                LeaseDurationSeconds = 90,
                LeaseHeartbeatSeconds = 20,
                DurablePollIntervalMilliseconds = 20,
                DurablePollMaxBackoffSeconds = 1,
                DurablePollJitterRatio = 0,
                WorkerAdmissionRetryJitterRatio = workerAdmissionRetryJitterRatio,
                WorkerId = workerId
            },
            workerExecutionAdmissionGate: gate,
            submissionAdmissionGate: TestAdmissionGates.OpenSubmission,
            hostOptions: new AgentHostOptions { Role = AgentHostRole.Worker },
            applicationLifetime: applicationLifetime);

    private sealed class MutableCountingProbe(DockerDaemonProbeStatus status) : IDockerDaemonProbe
    {
        private int _probeCount;
        private int _status = (int)status;

        public int ProbeCount => Volatile.Read(ref _probeCount);
        public DockerDaemonProbeStatus Status
        {
            get => (DockerDaemonProbeStatus)Volatile.Read(ref _status);
            set => Volatile.Write(ref _status, (int)value);
        }

        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _probeCount);
            return Task.FromResult(new DockerDaemonProbeResult(Status));
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref _timestamp, duration.Ticks);
    }

    private sealed class StubProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class ThrowingProbe(Exception exception) : IDockerDaemonProbe
    {
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<DockerDaemonProbeResult>(exception);
    }


    private sealed class SynchronouslyBlockingProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        private int _probeCount;
        public int ProbeCount => Volatile.Read(ref _probeCount);
        public TaskCompletionSource FirstProbeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _probeCount);
            FirstProbeStarted.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            return Task.FromResult(result);
        }
    }

    private sealed class BlockingProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _probeCount;

        public int ProbeCount => Volatile.Read(ref _probeCount);
        public TaskCompletionSource FirstProbeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _probeCount);
            FirstProbeStarted.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return result;
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class CooperativeBlockingAdmissionGate : IWorkerExecutionAdmissionGate
    {
        private int _checkCount;
        public int CheckCount => Volatile.Read(ref _checkCount);
        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _checkCount);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved.TrySetResult();
                throw;
            }
            throw new InvalidOperationException("unreachable cooperative gate continuation");
        }
    }

    private sealed class LateAcceptingAdmissionGate : IWorkerExecutionAdmissionGate
    {
        private readonly TaskCompletionSource _releaseFirst =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _checkCount;
        public int CheckCount => Volatile.Read(ref _checkCount);
        public TaskCompletionSource FirstCheckStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCheckCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _checkCount);
            if (call == 1)
            {
                FirstCheckStarted.TrySetResult();
                await _releaseFirst.Task;
                FirstCheckCompleted.TrySetResult();
                return WorkerExecutionAdmissionDecision.Accepted("late-gate-verified");
            }
            return WorkerExecutionAdmissionDecision.Accepted("recovered-gate-verified");
        }

        public void ReleaseFirst() => _releaseFirst.TrySetResult();
    }

    private sealed class LateFaultingAdmissionGate : IWorkerExecutionAdmissionGate
    {
        private readonly TaskCompletionSource _releaseFirst =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _checkCount;
        public int CheckCount => Volatile.Read(ref _checkCount);
        public TaskCompletionSource FirstCheckCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _checkCount);
            if (call == 1)
            {
                await _releaseFirst.Task;
                FirstCheckCompleted.TrySetResult();
                throw new InvalidOperationException("late admission failure");
            }
            return WorkerExecutionAdmissionDecision.Accepted("recovered-after-fault");
        }

        public void ReleaseFirst() => _releaseFirst.TrySetResult();
    }

    private sealed class SynchronouslyBlockingAdmissionGate : IWorkerExecutionAdmissionGate
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _checkCount;
        public int CheckCount => Volatile.Read(ref _checkCount);
        public TaskCompletionSource CheckCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _checkCount);
            _release.Wait();
            CheckCompleted.TrySetResult();
            return Task.FromResult(WorkerExecutionAdmissionDecision.Accepted("sync-gate-verified"));
        }

        public void Release() => _release.Set();
    }

    private sealed class StaticAdmissionGate(WorkerExecutionAdmissionDecision? decision)
        : IWorkerExecutionAdmissionGate
    {
        private int _checkCount;
        public int CheckCount => Volatile.Read(ref _checkCount);
        public TaskCompletionSource FirstCheckObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _checkCount);
            FirstCheckObserved.TrySetResult();
            return Task.FromResult(decision!);
        }
    }

    private sealed class MutableAdmissionGate(TimeSpan deniedRetryAfter) : IWorkerExecutionAdmissionGate
    {
        private int _allow;
        private int _deniedChecks;

        public TaskCompletionSource FirstDeniedCheckObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TwoDeniedChecksObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkerExecutionAdmissionDecision> CheckAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _allow) == 1)
                return Task.FromResult(WorkerExecutionAdmissionDecision.Accepted("test-allowed"));

            var deniedChecks = Interlocked.Increment(ref _deniedChecks);
            FirstDeniedCheckObserved.TrySetResult();
            if (deniedChecks >= 2)
                TwoDeniedChecksObserved.TrySetResult();
            return Task.FromResult(WorkerExecutionAdmissionDecision.Denied("test-denied", deniedRetryAfter));
        }

        public void Allow() => Volatile.Write(ref _allow, 1);
    }

    private sealed class CountingClaimStore : IAgentJobStore
    {
        private int _runClaimCount;
        private int _decisionClaimCount;

        public bool SupportsDistributedLeases => true;
        public int RunClaimCount => Volatile.Read(ref _runClaimCount);
        public int DecisionClaimCount => Volatile.Read(ref _decisionClaimCount);
        public TaskCompletionSource FirstRunClaimObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstDecisionClaimObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runClaimCount);
            FirstRunClaimObserved.TrySetResult();
            return Task.FromResult<AgentJobLease?>(null);
        }

        public Task<AgentJobLease?> TryClaimNextDecisionAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _decisionClaimCount);
            FirstDecisionClaimObserved.TrySetResult();
            return Task.FromResult<AgentJobLease?>(null);
        }
    }

    private sealed class RecoveringClaimStore : IAgentJobStore
    {
        private int _runClaimAttempts;
        private int _decisionClaimAttempts;

        public bool SupportsDistributedLeases => true;
        public int RunClaimAttempts => Volatile.Read(ref _runClaimAttempts);
        public int DecisionClaimAttempts => Volatile.Read(ref _decisionClaimAttempts);
        public TaskCompletionSource RunClaimRecovered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DecisionClaimRecovered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentJobSnapshot>> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AgentJobSnapshot>>([]);

        public Task SaveAsync(AgentJobSnapshot snapshot, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<AgentJobLease?> TryClaimNextAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _runClaimAttempts) == 1)
                throw new AgentJobFencingTokenExhaustedException();

            RunClaimRecovered.TrySetResult();
            return Task.FromResult<AgentJobLease?>(null);
        }

        public Task<AgentJobLease?> TryClaimNextDecisionAsync(
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _decisionClaimAttempts) == 1)
                throw new InvalidOperationException("simulated decision claim failure");

            DecisionClaimRecovered.TrySetResult();
            return Task.FromResult<AgentJobLease?>(null);
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        // These existing shutdown tests model an already-started host, not host startup.
        public TestHostApplicationLifetime() => _started.Cancel();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose()
        {
            _stopping.Cancel();
            _stopped.Cancel();
            _started.Dispose();
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }

    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("simulated worker admission logger failure");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ConcurrentQueue<Exception?> Exceptions { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
            Exceptions.Enqueue(exception);
        }
    }
}
