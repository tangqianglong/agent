using System.Collections.Concurrent;
using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

public sealed class DockerDaemonHealthCheckTests
{
    [Theory]
    [InlineData(DockerDaemonProbeStatus.Verified, HealthStatus.Healthy)]
    [InlineData(DockerDaemonProbeStatus.Unverified, HealthStatus.Degraded)]
    [InlineData(DockerDaemonProbeStatus.IdentityMismatch, HealthStatus.Unhealthy)]
    [InlineData(DockerDaemonProbeStatus.Unavailable, HealthStatus.Unhealthy)]
    [InlineData(DockerDaemonProbeStatus.TimedOut, HealthStatus.Unhealthy)]
    [InlineData(DockerDaemonProbeStatus.InvalidResponse, HealthStatus.Unhealthy)]
    [InlineData(DockerDaemonProbeStatus.InvalidConfiguration, HealthStatus.Unhealthy)]
    [InlineData(DockerDaemonProbeStatus.UnsupportedResourceLimits, HealthStatus.Unhealthy)]
    public async Task CheckHealthAsync_MapsProbeStatusWithoutDisclosingIdentity(
        DockerDaemonProbeStatus probeStatus,
        HealthStatus expectedHealthStatus)
    {
        const string expectedId = "expected-daemon-secret";
        const string actualId = "actual-daemon-secret";
        var check = CreateCheck(new StubProbe(new DockerDaemonProbeResult(probeStatus)));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(expectedHealthStatus, result.Status);
        Assert.DoesNotContain(expectedId, result.Description ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(actualId, result.Description ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckHealthAsync_UnexpectedFailureReturnsBoundedDescription()
    {
        const string sensitivePayload = "DOCKER_HOST=tcp://secret.example:2376";
        var logger = new CapturingLogger<DockerWorkerExecutionAdmissionGate>();
        var check = CreateCheck(
            new ThrowingProbe(new InvalidOperationException(sensitivePayload)),
            logger);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("Docker daemon identity probe failed.", result.Description);
        Assert.DoesNotContain("DOCKER_HOST", result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Messages, message =>
            message.Contains(sensitivePayload, StringComparison.Ordinal) ||
            message.Contains("secret.example", StringComparison.Ordinal));
        Assert.All(logger.Exceptions, exception => Assert.Null(exception));
    }

    [Fact]
    public async Task CheckHealthAsync_ReusesWorkerAdmissionSingleFlightCache()
    {
        var probe = new CountingProbe(new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified));
        var gate = CreateGate(probe);
        var check = new DockerDaemonHealthCheck(gate);

        var admission = await gate.CheckAsync();
        var readiness = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.True(admission.CanAcceptWork);
        Assert.Equal(HealthStatus.Healthy, readiness.Status);
        Assert.Equal(1, probe.ProbeCount);
    }

    [Fact]
    public async Task CheckHealthAsync_PropagatesProbeCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var check = CreateCheck(
            new ThrowingProbe(new OperationCanceledException(cancellation.Token)));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            check.CheckHealthAsync(new HealthCheckContext(), cancellation.Token));
    }

    private static DockerDaemonHealthCheck CreateCheck(
        IDockerDaemonProbe probe,
        ILogger<DockerWorkerExecutionAdmissionGate>? logger = null) =>
        new(CreateGate(probe, logger));

    private static DockerWorkerExecutionAdmissionGate CreateGate(
        IDockerDaemonProbe probe,
        ILogger<DockerWorkerExecutionAdmissionGate>? logger = null) =>
        new(
            probe,
            TimeProvider.System,
            new WorkerAdmissionRefreshDelay(0),
            logger ?? NullLogger<DockerWorkerExecutionAdmissionGate>.Instance);

    private sealed class StubProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class CountingProbe(DockerDaemonProbeResult result) : IDockerDaemonProbe
    {
        private int _probeCount;
        public int ProbeCount => Volatile.Read(ref _probeCount);

        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _probeCount);
            return Task.FromResult(result);
        }
    }

    private sealed class ThrowingProbe(Exception exception) : IDockerDaemonProbe
    {
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<DockerDaemonProbeResult>(exception);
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
