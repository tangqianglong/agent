using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Execution;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class DeploymentRouteWorkerExecutionAdmissionGateTests
{
    private static readonly CommandTargetEnvironmentFingerprint ExpectedTarget = new(
        CommandTargetEnvironmentContractProtocol.CurrentSchemaVersion,
        CommandTargetEnvironmentContractProtocol.DescriptorContractId,
        new string('a', 64));

    [Fact]
    public async Task CheckAsync_UnsignedDevelopmentRouteDoesNotRequireTargetRevalidation()
    {
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(
            new AgentDeploymentRouteAdmissionContext(
                DeploymentRouteIdentity(),
                TargetEnvironment: null,
                SignedAttestationAdmitted: false),
            provider,
            new ManualTimeProvider());

        var decision = await gate.CheckAsync();

        Assert.True(decision.CanAcceptWork);
        Assert.Equal("deployment-route-target-not-required", decision.ReasonCode);
        Assert.Equal(TimeSpan.Zero, decision.RetryAfter);
        Assert.Equal(0, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CheckAsync_ExactSignedTargetAllowsWork()
    {
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(SignedContext(ExpectedTarget), provider, new ManualTimeProvider());

        var decision = await gate.CheckAsync();

        Assert.True(decision.CanAcceptWork);
        Assert.Equal("deployment-route-target-verified", decision.ReasonCode);
        Assert.Equal(TimeSpan.Zero, decision.RetryAfter);
        Assert.Equal(1, provider.ComputeTargetCount);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("descriptor")]
    [InlineData("digest")]
    public async Task CheckAsync_AnySignedTargetIdentityMismatchFailsClosed(string mismatch)
    {
        var actual = mismatch switch
        {
            "schema" => ExpectedTarget with
            {
                SchemaVersion = CommandTargetEnvironmentContractProtocol.PreviousSchemaVersion
            },
            "descriptor" => ExpectedTarget with
            {
                DescriptorContractId = CommandTargetEnvironmentContractProtocol.PreviousDescriptorContractId
            },
            "digest" => ExpectedTarget with { Sha256 = new string('b', 64) },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var gate = CreateGate(
            SignedContext(ExpectedTarget),
            new MutableFingerprintProvider(actual),
            new ManualTimeProvider());

        var decision = await gate.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal("deployment-route-target-mismatch", decision.ReasonCode);
        Assert.Equal(DeploymentRouteWorkerExecutionAdmissionGate.DeniedRetryDelay, decision.RetryAfter);
    }

    [Fact]
    public async Task CheckAsync_SignedContextWithoutTargetFailsClosedWithoutCallingProvider()
    {
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(
            new AgentDeploymentRouteAdmissionContext(
                DeploymentRouteIdentity(),
                TargetEnvironment: null,
                SignedAttestationAdmitted: true),
            provider,
            new ManualTimeProvider());

        var decision = await gate.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal("deployment-route-target-unavailable", decision.ReasonCode);
        Assert.Equal(0, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CheckAsync_ProviderFailureUsesStableReasonAndDoesNotLogSensitivePayload()
    {
        const string sensitivePayload = @"C:\secret\git.exe target-digest=tenant-secret";
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        provider.SetException(new InvalidOperationException(sensitivePayload));
        var logger = new CapturingLogger<DeploymentRouteWorkerExecutionAdmissionGate>();
        var gate = new DeploymentRouteWorkerExecutionAdmissionGate(
            SignedContext(ExpectedTarget),
            provider,
            new ManualTimeProvider(),
            new WorkerAdmissionRefreshDelay(0),
            logger);

        var decision = await gate.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal("deployment-route-target-unavailable", decision.ReasonCode);
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains(sensitivePayload, StringComparison.Ordinal) ||
            message.Contains("tenant-secret", StringComparison.Ordinal) ||
            message.Contains(@"C:\secret", StringComparison.Ordinal));
        Assert.All(logger.Exceptions, exception => Assert.Null(exception));
    }

    [Fact]
    public async Task CheckAsync_CachesForFiveSecondsThenDetectsTargetDrift()
    {
        var clock = new ManualTimeProvider();
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(SignedContext(ExpectedTarget), provider, clock);

        var first = await gate.CheckAsync();
        provider.SetTarget(ExpectedTarget with { Sha256 = new string('b', 64) });
        var cached = await gate.CheckAsync();

        Assert.True(first.CanAcceptWork);
        Assert.True(cached.CanAcceptWork);
        Assert.Equal(1, provider.ComputeTargetCount);

        clock.Advance(DeploymentRouteWorkerExecutionAdmissionGate.VerificationRefreshInterval);
        var drifted = await gate.CheckAsync();

        Assert.False(drifted.CanAcceptWork);
        Assert.Equal("deployment-route-target-mismatch", drifted.ReasonCode);
        Assert.Equal(2, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CheckAsync_RefreshJitterShortensCacheWithoutWeakeningFiveSecondBound()
    {
        var clock = new ManualTimeProvider();
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(
            SignedContext(ExpectedTarget),
            provider,
            clock,
            new WorkerAdmissionRefreshDelay(0.2, () => 1));

        var first = await gate.CheckAsync();
        provider.SetTarget(ExpectedTarget with { Sha256 = new string('b', 64) });
        clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
        var stillCached = await gate.CheckAsync();
        clock.Advance(TimeSpan.FromTicks(1));
        var refreshed = await gate.CheckAsync();

        Assert.True(first.CanAcceptWork);
        Assert.True(stillCached.CanAcceptWork);
        Assert.False(refreshed.CanAcceptWork);
        Assert.Equal("deployment-route-target-mismatch", refreshed.ReasonCode);
        Assert.Equal(2, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CheckAsync_SingleFlightsConcurrentTargetRevalidation()
    {
        using var provider = new BlockingFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(SignedContext(ExpectedTarget), provider, new ManualTimeProvider());
        var checks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => gate.CheckAsync()))
            .ToArray();

        Assert.True(provider.Started.Wait(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, provider.ComputeTargetCount);
        provider.Release.Set();
        var decisions = await Task.WhenAll(checks).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.All(decisions, decision => Assert.True(decision.CanAcceptWork));
        Assert.Equal(1, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CheckAsync_ConcurrentCallerCancellationDoesNotDiscardSharedTargetRevalidation()
    {
        using var provider = new BlockingFingerprintProvider(ExpectedTarget);
        using var cancellation = new CancellationTokenSource();
        var gate = CreateGate(SignedContext(ExpectedTarget), provider, new ManualTimeProvider());
        var cancelledChecks = Enumerable.Range(0, 32)
            .Select(_ => gate.CheckAsync(cancellation.Token))
            .ToArray();

        Assert.True(provider.Started.Wait(TimeSpan.FromSeconds(2)));
        var survivingCheck = gate.CheckAsync(CancellationToken.None);
        cancellation.Cancel();
        provider.Release.Set();

        foreach (var cancelledCheck in cancelledChecks)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCheck);
        var decision = await survivingCheck.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(decision.CanAcceptWork);
        Assert.Equal(1, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CompositeGate_RouteDenialShortCircuitsRuntimeGate()
    {
        var route = new CountingAdmissionGate(
            WorkerExecutionAdmissionDecision.Denied(
                "deployment-route-target-mismatch",
                TimeSpan.FromSeconds(5)));
        var runtime = new CountingAdmissionGate(
            WorkerExecutionAdmissionDecision.Accepted("docker-daemon-verified"));
        var composite = new CompositeWorkerExecutionAdmissionGate(route, runtime);

        var decision = await composite.CheckAsync();

        Assert.Equal("deployment-route-target-mismatch", decision.ReasonCode);
        Assert.Equal(1, route.CheckCount);
        Assert.Equal(0, runtime.CheckCount);
    }

    [Fact]
    public async Task CompositeGate_RuntimeDenialStillFailsClosedAfterRouteVerification()
    {
        var route = new CountingAdmissionGate(
            WorkerExecutionAdmissionDecision.Accepted("deployment-route-target-verified"));
        var runtime = new CountingAdmissionGate(
            WorkerExecutionAdmissionDecision.Denied(
                "docker-daemon-identity-mismatch",
                TimeSpan.FromSeconds(5)));
        var composite = new CompositeWorkerExecutionAdmissionGate(route, runtime);

        var decision = await composite.CheckAsync();

        Assert.Equal("docker-daemon-identity-mismatch", decision.ReasonCode);
        Assert.Equal(1, route.CheckCount);
        Assert.Equal(1, runtime.CheckCount);
    }

    [Fact]
    public async Task ReadinessBecomesUnhealthyAfterTargetDriftOrVerificationFailure()
    {
        var clock = new ManualTimeProvider();
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(SignedContext(ExpectedTarget), provider, clock);
        var check = new DeploymentRouteHealthCheck(gate);

        var verified = await check.CheckHealthAsync(new HealthCheckContext());
        provider.SetTarget(ExpectedTarget with { Sha256 = new string('b', 64) });
        clock.Advance(DeploymentRouteWorkerExecutionAdmissionGate.VerificationRefreshInterval);
        var drifted = await check.CheckHealthAsync(new HealthCheckContext());
        provider.SetException(new InvalidOperationException("sensitive-target-path"));
        clock.Advance(DeploymentRouteWorkerExecutionAdmissionGate.VerificationRefreshInterval);
        var unavailable = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, verified.Status);
        Assert.Equal(HealthStatus.Unhealthy, drifted.Status);
        Assert.Equal(
            "Worker deployment-route target does not match the signed attestation.",
            drifted.Description);
        Assert.Equal(HealthStatus.Unhealthy, unavailable.Status);
        Assert.Equal("Worker deployment-route target could not be verified.", unavailable.Description);
        Assert.DoesNotContain("sensitive-target-path", unavailable.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MetricsExposeOnlyBoundedOutcomeTag()
    {
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    "coding_agent.worker.deployment_route_admission.checks" or
                    "coding_agent.worker.deployment_route_admission.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, value, tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, value, tags.ToArray())));
        listener.Start();

        await CreateGate(
            SignedContext(ExpectedTarget),
            new MutableFingerprintProvider(ExpectedTarget),
            new ManualTimeProvider()).CheckAsync();
        await CreateGate(
            SignedContext(ExpectedTarget),
            new MutableFingerprintProvider(ExpectedTarget with { Sha256 = new string('b', 64) }),
            new ManualTimeProvider()).CheckAsync();
        var unavailableProvider = new MutableFingerprintProvider(ExpectedTarget);
        unavailableProvider.SetException(new InvalidOperationException("path-and-digest-secret"));
        await CreateGate(
            SignedContext(ExpectedTarget),
            unavailableProvider,
            new ManualTimeProvider()).CheckAsync();
        await CreateGate(
            new AgentDeploymentRouteAdmissionContext(
                DeploymentRouteIdentity(),
                TargetEnvironment: null,
                SignedAttestationAdmitted: false),
            new MutableFingerprintProvider(ExpectedTarget),
            new ManualTimeProvider()).CheckAsync();

        Assert.Contains(measurements, measurement => measurement.HasOutcome("verified"));
        Assert.Contains(measurements, measurement => measurement.HasOutcome("mismatch"));
        Assert.Contains(measurements, measurement => measurement.HasOutcome("unavailable"));
        Assert.Contains(measurements, measurement => measurement.HasOutcome("not-required"));
        Assert.All(measurements, measurement =>
        {
            Assert.Single(measurement.Tags);
            Assert.Equal("outcome", measurement.Tags[0].Key);
            Assert.Contains(
                measurement.Tags[0].Value as string,
                new[] { "verified", "not-required", "mismatch", "unavailable" });
        });
    }

    [Fact]
    public async Task RefreshDelayMetricUsesBoundedGateTagAndReportsEffectiveDelay()
    {
        var measurements = new ConcurrentQueue<CapturedMeasurement>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == "coding_agent.worker.runtime_admission.refresh_delay")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Enqueue(new CapturedMeasurement(instrument.Name, value, tags.ToArray())));
        listener.Start();
        var gate = CreateGate(
            SignedContext(ExpectedTarget),
            new MutableFingerprintProvider(ExpectedTarget),
            new ManualTimeProvider(),
            new WorkerAdmissionRefreshDelay(0.2, () => 1));

        await gate.CheckAsync();

        var measurement = Assert.Single(measurements);
        Assert.Equal("coding_agent.worker.runtime_admission.refresh_delay", measurement.Name);
        Assert.Equal(4_000d, Assert.IsType<double>(measurement.Value));
        Assert.True(measurement.HasGate("deployment-route"));
    }

    [Fact]
    public async Task CheckAsync_HostileMetricListenerDoesNotChangeDecisionOrCache()
    {
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name is
                    "coding_agent.worker.deployment_route_admission.checks" or
                    "coding_agent.worker.deployment_route_admission.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("simulated deployment-route metric listener failure"));
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("simulated deployment-route metric listener failure"));
        listener.Start();
        var provider = new MutableFingerprintProvider(ExpectedTarget);
        var gate = CreateGate(SignedContext(ExpectedTarget), provider, new ManualTimeProvider());

        var first = await gate.CheckAsync();
        var cached = await gate.CheckAsync();

        Assert.True(first.CanAcceptWork);
        Assert.Equal("deployment-route-target-verified", first.ReasonCode);
        Assert.Equal(first, cached);
        Assert.Equal(1, provider.ComputeTargetCount);
    }

    [Fact]
    public async Task CheckAsync_HostileLoggerDoesNotChangeDecisionOrCache()
    {
        var provider = new MutableFingerprintProvider(
            ExpectedTarget with { Sha256 = new string('b', 64) });
        var gate = new DeploymentRouteWorkerExecutionAdmissionGate(
            SignedContext(ExpectedTarget),
            provider,
            new ManualTimeProvider(),
            new WorkerAdmissionRefreshDelay(0),
            new ThrowingLogger<DeploymentRouteWorkerExecutionAdmissionGate>());

        var first = await gate.CheckAsync();
        var cached = await gate.CheckAsync();

        Assert.False(first.CanAcceptWork);
        Assert.Equal("deployment-route-target-mismatch", first.ReasonCode);
        Assert.Equal(first, cached);
        Assert.Equal(1, provider.ComputeTargetCount);
    }

    private static DeploymentRouteWorkerExecutionAdmissionGate CreateGate(
        AgentDeploymentRouteAdmissionContext context,
        ICommandExecutionEnvironmentFingerprintProvider provider,
        TimeProvider timeProvider,
        WorkerAdmissionRefreshDelay? refreshDelay = null) =>
        new(
            context,
            provider,
            timeProvider,
            refreshDelay ?? new WorkerAdmissionRefreshDelay(0),
            NullLogger<DeploymentRouteWorkerExecutionAdmissionGate>.Instance);

    private static AgentDeploymentRouteAdmissionContext SignedContext(
        CommandTargetEnvironmentFingerprint target) =>
        new(DeploymentRouteIdentity(), target, SignedAttestationAdmitted: true);

    private static AgentDeploymentRouteIdentity DeploymentRouteIdentity() =>
        new(AgentDeploymentRouteIdentityProtocol.CurrentSchemaVersion, new string('d', 64));

    private sealed class MutableFingerprintProvider(CommandTargetEnvironmentFingerprint target)
        : ICommandExecutionEnvironmentFingerprintProvider
    {
        private CommandTargetEnvironmentFingerprint _target = target;
        private Exception? _exception;
        private int _computeTargetCount;

        public int ComputeTargetCount => Volatile.Read(ref _computeTargetCount);

        public CommandExecutionEnvironmentFingerprint Compute(
            ShellCommand command,
            string workingDirectoryIdentity) =>
            throw new NotSupportedException();

        public CommandTargetEnvironmentFingerprint ComputeTarget()
        {
            Interlocked.Increment(ref _computeTargetCount);
            var exception = Volatile.Read(ref _exception);
            if (exception is not null)
                throw exception;
            return Volatile.Read(ref _target);
        }

        public void SetTarget(CommandTargetEnvironmentFingerprint value)
        {
            Volatile.Write(ref _target, value);
            Volatile.Write(ref _exception, null);
        }

        public void SetException(Exception exception) =>
            Volatile.Write(ref _exception, exception);
    }

    private sealed class BlockingFingerprintProvider(CommandTargetEnvironmentFingerprint target)
        : ICommandExecutionEnvironmentFingerprintProvider, IDisposable
    {
        private int _computeTargetCount;

        public ManualResetEventSlim Started { get; } = new(initialState: false);
        public ManualResetEventSlim Release { get; } = new(initialState: false);
        public int ComputeTargetCount => Volatile.Read(ref _computeTargetCount);

        public CommandExecutionEnvironmentFingerprint Compute(
            ShellCommand command,
            string workingDirectoryIdentity) =>
            throw new NotSupportedException();

        public CommandTargetEnvironmentFingerprint ComputeTarget()
        {
            Interlocked.Increment(ref _computeTargetCount);
            Started.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Test did not release target computation.");
            return target;
        }

        public void Dispose()
        {
            Started.Dispose();
            Release.Dispose();
        }
    }

    private sealed class CountingAdmissionGate(WorkerExecutionAdmissionDecision decision)
        : IWorkerExecutionAdmissionGate
    {
        private int _checkCount;
        public int CheckCount => Volatile.Read(ref _checkCount);

        public Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _checkCount);
            return Task.FromResult(decision);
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
            throw new InvalidOperationException("simulated deployment-route logger failure");
    }

    private sealed record CapturedMeasurement(
        string Name,
        object Value,
        KeyValuePair<string, object?>[] Tags)
    {
        public bool HasOutcome(string outcome) =>
            Tags.Length == 1 &&
            Tags[0].Key == "outcome" &&
            Equals(Tags[0].Value, outcome);

        public bool HasGate(string gate) =>
            Tags.Length == 1 &&
            Tags[0].Key == "gate" &&
            Equals(Tags[0].Value, gate);
    }
}
