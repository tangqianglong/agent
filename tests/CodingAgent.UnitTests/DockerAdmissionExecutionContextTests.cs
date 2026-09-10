using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Logging;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class DockerAdmissionExecutionContextTests
{
    private static readonly AsyncLocal<string?> RequestState = new();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    public static IEnumerable<object[]> SharedModes() =>
        from suppressed in new[] { false, true }
        from synchronous in new[] { false, true }
        from cancelled in new[] { false, true }
        select new object[] { suppressed, synchronous, cancelled };

    public static IEnumerable<object[]> FailureModes() =>
        from suppressed in new[] { false, true }
        from probeThrows in new[] { false, true }
        from loggerThrows in new[] { false, true }
        select new object[] { suppressed, probeThrows, loggerThrows };

    [Theory]
    [MemberData(nameof(SharedModes))]
    public async Task SharedProbe_DetachesBothCallers_AndRetainsPhysicalOwnership(
        bool suppressed, bool synchronous, bool cancelFirst)
    {
        var logger = new ContextLogger();
        var probe = new ControlledProbe(logger, synchronous ? 2 : 1);
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        using var cancellation = new CancellationTokenSource();
        Task<DockerRuntimeOperationAdmissionDecision>? first = null;
        Task<DockerRuntimeOperationAdmissionDecision>? second = null;
        try
        {
            first = InCaller(logger, "first", suppressed,
                () => Fresh(gate, cancellation.Token));
            await probe.Entered.Task.WaitAsync(Bound);
            second = InCaller(logger, "second", false, () => Fresh(gate));
            if (cancelFirst)
            {
                cancellation.Cancel();
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => first.WaitAsync(Bound));
                Assert.Equal(cancellation.Token, error.CancellationToken);
                Assert.False(probe.Token.CanBeCanceled);
                Assert.False(second.IsCompleted);
            }

            probe.Release.TrySetResult();
            var result = await second.WaitAsync(Bound);
            if (!cancelFirst)
                Assert.Equal(result, await first.WaitAsync(Bound));
            Assert.Equal(DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"), result);
            Assert.Equal(1, probe.Calls);
            Assert.Equal(2, probe.Ambients.Count);
            Assert.All(probe.Ambients, AssertDetached);
            AssertDetached(Assert.Single(logger.Events).Ambient);
        }
        finally
        {
            probe.Release.TrySetResult();
            await ObserveAsync(first);
            await ObserveAsync(second);
        }
    }

    [Theory]
    [MemberData(nameof(FailureModes))]
    public async Task ImmediateProbe_AndAllFailureDiagnostics_AreDetached_WithoutWeakeningDenial(
        bool suppressed, bool probeThrows, bool loggerThrows)
    {
        var logger = new ContextLogger { ThrowOnLog = loggerThrows };
        var probe = new ControlledProbe(logger, mode: 0) { ThrowOnProbe = probeThrows };
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        var result = await InCaller(logger, "immediate", suppressed, () => Fresh(gate)).WaitAsync(Bound);

        Assert.Equal(probeThrows || loggerThrows
            ? DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-unavailable")
            : DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"), result);
        Assert.Equal(1, probe.Calls);
        Assert.False(probe.Token.CanBeCanceled);
        Assert.Equal(2, probe.Ambients.Count);
        Assert.All(probe.Ambients, AssertDetached);
        Assert.Equal(probeThrows || loggerThrows ? 2 : 1, logger.Events.Count);
        Assert.All(logger.Events, entry =>
        {
            AssertDetached(entry.Ambient);
            Assert.Null(entry.Exception);
            Assert.DoesNotContain("fixture-sensitive-payload", entry.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(DockerDaemonProbeStatus.Verified, true, "docker-daemon-verified")]
    [InlineData(DockerDaemonProbeStatus.Unverified, true, "docker-daemon-unpinned")]
    [InlineData(DockerDaemonProbeStatus.IdentityMismatch, false, "docker-daemon-identity-mismatch")]
    [InlineData(DockerDaemonProbeStatus.TlsPeerVerificationFailed, false, "docker-daemon-tls-peer-verification-failed")]
    [InlineData(DockerDaemonProbeStatus.Unavailable, false, "docker-daemon-unavailable")]
    [InlineData(DockerDaemonProbeStatus.TimedOut, false, "docker-daemon-probe-timeout")]
    [InlineData(DockerDaemonProbeStatus.InvalidResponse, false, "docker-daemon-invalid-response")]
    [InlineData(DockerDaemonProbeStatus.InvalidConfiguration, false, "docker-daemon-invalid-configuration")]
    public async Task StatusMappingAndCallerDiagnostics_KeepTheirExistingOwnership(
        DockerDaemonProbeStatus status, bool accepted, string reason)
    {
        var logger = new ContextLogger();
        var probe = new ControlledProbe(logger, mode: 0) { Status = status };
        var gate = new DockerDaemonRuntimeOperationAdmissionGate(probe, logger);
        var instrumentName = AgentDiagnostics.DockerRuntimeOperationAdmissionDenied.Name;
        var measurements = new ConcurrentQueue<(AmbientSnapshot Ambient, long Value, string Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == AgentDiagnostics.SourceName && instrument.Name == instrumentName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            measurements.Enqueue((Capture(logger), value,
                string.Join("|", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}")))));
        listener.Start();
        var result = await InCaller(logger, "status", false, () => Fresh(gate)).WaitAsync(Bound);

        Assert.Equal(new DockerRuntimeOperationAdmissionDecision(accepted, reason), result);
        Assert.Equal(1, probe.Calls);
        Assert.All(probe.Ambients, AssertDetached);
        AssertDetached(Assert.Single(logger.Events).Ambient);
        if (accepted)
        {
            Assert.Empty(measurements);
        }
        else
        {
            var measurement = Assert.Single(measurements);
            Assert.Equal("docker-context-test:status", measurement.Ambient.Request);
            Assert.NotNull(measurement.Ambient.Activity);
            Assert.Equal("docker-context-test:status", measurement.Ambient.Scopes);
            Assert.Equal(1, measurement.Value);
            Assert.Equal($"operation=command-dispatch|reason={reason}", measurement.Tags);
        }
    }

    private static Task<DockerRuntimeOperationAdmissionDecision> Fresh(
        DockerDaemonRuntimeOperationAdmissionGate gate, CancellationToken token = default) =>
        gate.CheckAsync(DockerRuntimeOperationKind.CommandDispatch, DockerRuntimeAdmissionFreshness.Fresh, token);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static T InCaller<T>(ContextLogger logger, string name, bool suppressFlow, Func<T> action)
    {
        var before = Capture(logger);
        var flowBefore = ExecutionContext.IsFlowSuppressed();
        var previous = RequestState.Value;
        T result;
        try
        {
            RequestState.Value = "docker-context-test:" + name;
            using var activity = new Activity("docker-context-test:" + name).Start();
            using var scope = logger.BeginScope("docker-context-test:" + name);
            var current = Capture(logger);
            if (suppressFlow && !flowBefore)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    result = action();
                    Assert.True(ExecutionContext.IsFlowSuppressed());
                    Assert.Equal(current, Capture(logger));
                }
            }
            else
            {
                result = action();
                Assert.Equal(flowBefore, ExecutionContext.IsFlowSuppressed());
                Assert.Equal(current, Capture(logger));
            }
        }
        finally
        {
            RequestState.Value = previous;
        }
        Assert.Equal(flowBefore, ExecutionContext.IsFlowSuppressed());
        Assert.Equal(before, Capture(logger));
        return result;
    }

    private static AmbientSnapshot Capture(ContextLogger logger)
    {
        var scopes = new List<string>();
        logger.Scopes.ForEachScope((scope, values) => values.Add(scope?.ToString() ?? "<null>"), scopes);
        return new AmbientSnapshot(RequestState.Value, Activity.Current, string.Join("|", scopes));
    }

    private static void AssertDetached(AmbientSnapshot snapshot)
    {
        Assert.Null(snapshot.Request);
        Assert.Null(snapshot.Activity);
        Assert.Equal(string.Empty, snapshot.Scopes);
    }

    private static async Task ObserveAsync(Task? task)
    {
        if (task is null)
            return;
        try
        {
            await task.WaitAsync(Bound);
        }
        catch (Exception) when (task.IsCompleted)
        {
            _ = task.Exception;
        }
    }

    private sealed record AmbientSnapshot(string? Request, Activity? Activity, string Scopes);
    private sealed record LogEntry(string Message, Exception? Exception, AmbientSnapshot Ambient);

    private sealed class ContextLogger : ILogger<DockerDaemonRuntimeOperationAdmissionGate>
    {
        public LoggerExternalScopeProvider Scopes { get; } = new();
        public ConcurrentQueue<LogEntry> Events { get; } = new();
        public bool ThrowOnLog { get; init; }
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Events.Enqueue(new LogEntry(formatter(state, exception), exception, Capture(this)));
            if (ThrowOnLog)
                throw new IOException("fixture-sensitive-payload");
        }
    }

    // 0: synchronous completion; 1: asynchronous hold; 2: synchronously blocking startup.
    private sealed class ControlledProbe(ContextLogger logger, int mode) : IDockerDaemonProbe
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource Entered { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();
        public ConcurrentQueue<AmbientSnapshot> Ambients { get; } = new();
        public CancellationToken Token { get; private set; }
        public bool ThrowOnProbe { get; init; }
        public DockerDaemonProbeStatus Status { get; init; } = DockerDaemonProbeStatus.Verified;

        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Token = cancellationToken;
            Ambients.Enqueue(Capture(logger));
            Entered.TrySetResult();
            if (mode == 1)
                return CompleteLaterAsync();
            if (mode == 2)
                Release.Task.WaitAsync(Bound).GetAwaiter().GetResult();
            return Task.FromResult(Complete());
        }

        private async Task<DockerDaemonProbeResult> CompleteLaterAsync()
        {
            await Release.Task.WaitAsync(Bound);
            return Complete();
        }

        private DockerDaemonProbeResult Complete()
        {
            Ambients.Enqueue(Capture(logger));
            if (ThrowOnProbe)
                throw new InvalidOperationException("fixture-sensitive-payload");
            return new DockerDaemonProbeResult(Status);
        }
    }
}
