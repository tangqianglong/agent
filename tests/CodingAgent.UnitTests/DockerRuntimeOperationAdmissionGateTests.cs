using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class DockerRuntimeOperationAdmissionGateTests
{
    [Theory]
    [InlineData(DockerDaemonProbeStatus.Verified, true, "docker-daemon-verified")]
    [InlineData(DockerDaemonProbeStatus.Unverified, true, "docker-daemon-unpinned")]
    [InlineData(DockerDaemonProbeStatus.IdentityMismatch, false, "docker-daemon-identity-mismatch")]
    [InlineData(
        DockerDaemonProbeStatus.TlsPeerVerificationFailed,
        false,
        "docker-daemon-tls-peer-verification-failed")]
    [InlineData(DockerDaemonProbeStatus.Unavailable, false, "docker-daemon-unavailable")]
    [InlineData(DockerDaemonProbeStatus.TimedOut, false, "docker-daemon-probe-timeout")]
    [InlineData(DockerDaemonProbeStatus.InvalidResponse, false, "docker-daemon-invalid-response")]
    [InlineData(DockerDaemonProbeStatus.InvalidConfiguration, false, "docker-daemon-invalid-configuration")]
    [InlineData(DockerDaemonProbeStatus.UnsupportedResourceLimits, false, "docker-daemon-resource-limits-unsupported")]
    public async Task CheckAsync_MapsProbeStatusFailClosed(
        DockerDaemonProbeStatus status,
        bool expectedCanExecute,
        string expectedReason)
    {
        var gate = CreateGate(new StubProbe(new DockerDaemonProbeResult(status)));

        var decision = await gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            CancellationToken.None);

        Assert.Equal(expectedCanExecute, decision.CanExecute);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Fact]
    public async Task CachedChecks_AreSingleFlightAndReuseShortMonotonicCache()
    {
        var probe = new BlockingProbe(new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = CreateGate(probe);
        var checks = Enumerable.Range(0, 32)
            .Select(_ => gate.CheckAsync(
                DockerRuntimeOperationKind.Reconciliation,
                DockerRuntimeAdmissionFreshness.Cached,
                CancellationToken.None))
            .ToArray();

        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        probe.Release.TrySetResult();
        var decisions = await Task.WhenAll(checks);
        var immediate = await gate.CheckAsync(
            DockerRuntimeOperationKind.Reconciliation,
            DockerRuntimeAdmissionFreshness.Cached,
            CancellationToken.None);

        Assert.All(decisions, decision => Assert.True(decision.CanExecute));
        Assert.True(immediate.CanExecute);
        Assert.Equal(1, probe.CallCount);
    }

    [Fact]
    public void CachedValidity_IsEvaluatedAtRequestTime()
    {
        const long completedAtTimestamp = 100;
        const long expiresAtTimestamp = 200;

        Assert.True(DockerDaemonRuntimeOperationAdmissionGate.CanUse(
            DockerRuntimeAdmissionFreshness.Cached,
            requestedAtTimestamp: 199,
            completedAtTimestamp,
            expiresAtTimestamp));
        Assert.False(DockerDaemonRuntimeOperationAdmissionGate.CanUse(
            DockerRuntimeAdmissionFreshness.Cached,
            requestedAtTimestamp: 200,
            completedAtTimestamp,
            expiresAtTimestamp));
        Assert.True(DockerDaemonRuntimeOperationAdmissionGate.CanUse(
            DockerRuntimeAdmissionFreshness.Fresh,
            requestedAtTimestamp: 99,
            completedAtTimestamp,
            expiresAtTimestamp));
        Assert.False(DockerDaemonRuntimeOperationAdmissionGate.CanUse(
            DockerRuntimeAdmissionFreshness.Fresh,
            requestedAtTimestamp: 101,
            completedAtTimestamp,
            expiresAtTimestamp));
    }

    [Fact]
    public async Task ConcurrentFreshChecks_CoalesceButSequentialFreshCheckReprobes()
    {
        var probe = new BlockingProbe(new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = CreateGate(probe);
        var firstWave = Enumerable.Range(0, 16)
            .Select(_ => gate.CheckAsync(
                DockerRuntimeOperationKind.CommandDispatch,
                DockerRuntimeAdmissionFreshness.Fresh,
                CancellationToken.None))
            .ToArray();

        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        probe.Release.TrySetResult();
        await Task.WhenAll(firstWave);
        Assert.Equal(1, probe.CallCount);

        var second = await gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            CancellationToken.None);

        Assert.True(second.CanExecute);
        Assert.Equal(2, probe.CallCount);
    }

    [Fact]
    public async Task UnexpectedProbeException_DeniesWithoutLoggingExceptionPayload()
    {
        const string sensitive = "tcp://private-daemon:2376 actual-daemon-id";
        var logger = new CapturingLogger<DockerDaemonRuntimeOperationAdmissionGate>();
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(
            new ThrowingProbe(new InvalidOperationException(sensitive)),
            logger);

        var decision = await gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            CancellationToken.None);

        Assert.False(decision.CanExecute);
        Assert.Equal("docker-daemon-unavailable", decision.Reason);
        Assert.DoesNotContain(logger.Messages, message => message.Contains(sensitive, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Exceptions, exception => exception is not null);
        Assert.Contains(logger.Messages, message => message.Contains(
            typeof(InvalidOperationException).FullName!,
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentCallerCancellation_DoesNotAbortSharedProbeOrCauseASecondPhysicalProbe()
    {
        var probe = new BlockingProbe(new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = CreateGate(probe);
        using var cancellation = new CancellationTokenSource();
        var cancelledChecks = Enumerable.Range(0, 32)
            .Select(_ => gate.CheckAsync(
                DockerRuntimeOperationKind.CommandDispatch,
                DockerRuntimeAdmissionFreshness.Fresh,
                cancellation.Token))
            .ToArray();

        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var survivingCheck = gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            CancellationToken.None);

        cancellation.Cancel();
        foreach (var cancelledCheck in cancelledChecks)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCheck);
        probe.Release.TrySetResult();

        var decision = await survivingCheck;
        Assert.True(decision.CanExecute);
        Assert.Equal(1, probe.CallCount);
    }

    [Fact]
    public async Task SynchronousProbeStartup_IsolatedFromCallerAndRemainsSingleFlight()
    {
        var probe = new SynchronouslyBlockingProbe(
            new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = CreateGate(probe);
        using var cancellation = new CancellationTokenSource();

        var cancelledCheck = gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            cancellation.Token);
        await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var survivingCheck = gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            CancellationToken.None);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCheck);
        probe.Release.TrySetResult();

        var decision = await survivingCheck.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(decision.CanExecute);
        Assert.Equal(1, probe.CallCount);
    }

    [Fact]
    public async Task DeniedMetric_UsesOnlyBoundedOperationAndReasonTags()
    {
        // Initialize diagnostics before subscribing: publication callbacks can run during
        // static initialization, before this counter field has been assigned.
        var deniedInstrumentName = AgentDiagnostics.DockerRuntimeOperationAdmissionDenied.Name;
        var measurements = new ConcurrentQueue<IReadOnlyDictionary<string, object?>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                instrument.Name == deniedInstrumentName)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            measurements.Enqueue(tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value));
        });
        listener.Start();

        // Exercise the defensive fallback at its actual emission boundary. Unknown operations
        // are now rejected by CheckAsync before any probe or metric can be emitted.
        var recordDenied = typeof(DockerDaemonRuntimeOperationAdmissionGate).GetMethod(
            "RecordDenied",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(recordDenied);
        recordDenied.Invoke(null, new object[]
        {
            (DockerRuntimeOperationKind)int.MaxValue,
            "docker-daemon-identity-mismatch"
        });

        var measurement = Assert.Single(measurements);
        Assert.Equal("unknown", measurement["operation"]);
        Assert.Equal("docker-daemon-identity-mismatch", measurement["reason"]);
        Assert.Equal(2, measurement.Count);
        measurements.Clear();

        // Also retain end-to-end denial/metric coverage through the public admission gate.
        var gate = CreateGate(new StubProbe(
            new DockerDaemonProbeResult(DockerDaemonProbeStatus.IdentityMismatch)));
        var decision = await gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch,
            DockerRuntimeAdmissionFreshness.Fresh,
            CancellationToken.None);

        Assert.False(decision.CanExecute);
        Assert.Equal("docker-daemon-identity-mismatch", decision.Reason);
        measurement = Assert.Single(measurements);
        Assert.Equal("command-dispatch", measurement["operation"]);
        Assert.Equal("docker-daemon-identity-mismatch", measurement["reason"]);
        Assert.Equal(2, measurement.Count);
    }

    private static DockerDaemonRuntimeOperationAdmissionGate CreateGate(IDockerDaemonProbe probe) =>
        new(probe, NullLogger<DockerDaemonRuntimeOperationAdmissionGate>.Instance);

    private sealed class StubProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }

    private sealed class ThrowingProbe(Exception exception) : IDockerDaemonProbe
    {
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<DockerDaemonProbeResult>(exception);
    }


    private sealed class SynchronouslyBlockingProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            Started.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            return Task.FromResult(result);
        }
    }

    private sealed class BlockingProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return result;
        }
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
