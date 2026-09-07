using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(WorkerMetricsCollection.Name)]
public sealed class DockerAdmissionLogTransitionRecoveryTests
{
    private const string Unavailable = "docker-daemon-unavailable";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static IEnumerable<object[]> StatusAndDiagnosticModes() =>
        from status in Enumerable.Range(0, 8)
        from throwsDiagnostic in new[] { false, true }
        select new object[] { status, throwsDiagnostic };

    public static IEnumerable<object[]> PriorStatusCases() =>
        from allowed in Enumerable.Range(0, 2)
        from denied in Enumerable.Range(2, 6)
        from throwsDiagnostic in new[] { false, true }
        select new object[] { allowed, denied, throwsDiagnostic };

    public static IEnumerable<object[]> StatusCases() => Enumerable.Range(0, 8).Select(id => new object[] { id });
    public static IEnumerable<object[]> ConcurrentCases() =>
        from status in Enumerable.Range(0, 2)
        from operation in Enumerable.Range(0, 6)
        select new object[] { status, operation };

    [Theory]
    [MemberData(nameof(StatusAndDiagnosticModes))]
    public async Task RepeatedFailedTransitions_NeverBecomeAdmissionEvidence(int status, bool throwsDiagnostic)
    {
        var probe = new ImmediateProbe((DockerDaemonProbeStatus)status);
        using var fixture = new Fixture(probe, throwsDiagnostic);
        fixture.Sink.FailTransitions = true;
        var results = new List<DockerRuntimeOperationAdmissionDecision>();
        for (var attempt = 0; attempt < 3; attempt++)
            results.Add(await Fresh(fixture.Gate));

        Assert.True(results.All(r => !r.CanExecute && r.Reason == Unavailable),
            $"failed transition reused; accepted_count={results.Count(r => r.CanExecute)}; unavailable_count={results.Count(r => r.Reason == Unavailable)}");
        Assert.Equal(3, probe.CallCount);
        Assert.Equal(3, fixture.Sink.TransitionAttempts);
        Assert.Equal(0, fixture.Sink.SuccessfulTransitions);
        fixture.Sink.AssertSanitizedDiagnostics();
    }

    [Theory]
    [MemberData(nameof(StatusAndDiagnosticModes))]
    public async Task RecoveredSink_MustLogBeforeRememberingStatus(int status, bool throwsDiagnostic)
    {
        var probe = new ImmediateProbe((DockerDaemonProbeStatus)status);
        using var fixture = new Fixture(probe, throwsDiagnostic);
        fixture.Sink.FailTransitions = true;
        Assert.Equal(DockerRuntimeOperationAdmissionDecision.Denied(Unavailable), await Fresh(fixture.Gate));
        fixture.Sink.FailTransitions = false;
        Assert.Equal(Expected(status), await Fresh(fixture.Gate));
        Assert.Equal(Expected(status), await Fresh(fixture.Gate));
        Assert.Equal(3, probe.CallCount);
        Assert.Equal(2, fixture.Sink.TransitionAttempts);
        Assert.Equal(1, fixture.Sink.SuccessfulTransitions);
        fixture.Sink.AssertSanitizedDiagnostics();
    }

    [Theory]
    [MemberData(nameof(PriorStatusCases))]
    public async Task ReturningToEarlierSuccess_AfterFailedTransitionStillRequiresLogging(
        int allowed, int denied, bool throwsDiagnostic)
    {
        var probe = new ImmediateProbe((DockerDaemonProbeStatus)allowed);
        using var fixture = new Fixture(probe, throwsDiagnostic);
        Assert.Equal(Expected(allowed), await Fresh(fixture.Gate));
        fixture.Sink.FailTransitions = true;
        probe.Status = (DockerDaemonProbeStatus)denied;
        Assert.Equal(DockerRuntimeOperationAdmissionDecision.Denied(Unavailable), await Fresh(fixture.Gate));
        probe.Status = (DockerDaemonProbeStatus)allowed;
        Assert.Equal(DockerRuntimeOperationAdmissionDecision.Denied(Unavailable), await Fresh(fixture.Gate));
        Assert.Equal(3, fixture.Sink.TransitionAttempts);
        Assert.Equal(1, fixture.Sink.SuccessfulTransitions);
        Assert.Equal(3, probe.CallCount);
        fixture.Sink.AssertSanitizedDiagnostics();
    }

    [Theory]
    [MemberData(nameof(StatusCases))]
    public async Task HealthySink_SuppressesOnlyStableSuccessfulTransitions(int status)
    {
        var probe = new ImmediateProbe((DockerDaemonProbeStatus)status);
        using var fixture = new Fixture(probe, throwsDiagnostic: false);
        Assert.Equal(Expected(status), await Fresh(fixture.Gate));
        Assert.Equal(Expected(status), await Fresh(fixture.Gate));
        Assert.Equal(1, fixture.Sink.TransitionAttempts);
        var other = status == 0 ? 2 : 0;
        probe.Status = (DockerDaemonProbeStatus)other;
        Assert.Equal(Expected(other), await Fresh(fixture.Gate));
        probe.Status = (DockerDaemonProbeStatus)status;
        Assert.Equal(Expected(status), await Fresh(fixture.Gate));
        Assert.Equal(3, fixture.Sink.TransitionAttempts);
        Assert.Equal(3, fixture.Sink.SuccessfulTransitions);
        Assert.Equal(4, probe.CallCount);
    }

    [Theory]
    [MemberData(nameof(ConcurrentCases))]
    public async Task ConcurrentFreshWaves_RemainSingleFlightAcrossFailureAndRecovery(int status, int operation)
    {
        var probe = new WaveProbe((DockerDaemonProbeStatus)status);
        using var fixture = new Fixture(probe, throwsDiagnostic: true);
        fixture.Sink.FailTransitions = true;
        var first = await Wave(fixture.Gate, probe, 0, (DockerRuntimeOperationKind)operation);
        var second = await Wave(fixture.Gate, probe, 1, (DockerRuntimeOperationKind)operation);
        fixture.Sink.FailTransitions = false;
        var recovered = await Wave(fixture.Gate, probe, 2, (DockerRuntimeOperationKind)operation);

        Assert.All(first, result => Assert.Equal(DockerRuntimeOperationAdmissionDecision.Denied(Unavailable), result));
        Assert.True(second.All(result => !result.CanExecute && result.Reason == Unavailable),
            $"second fresh wave bypassed failed transition; accepted_count={second.Count(result => result.CanExecute)}");
        Assert.All(recovered, result => Assert.Equal(Expected(status), result));
        Assert.Equal(3, probe.CallCount);
        Assert.False(probe.Overlapped);
        Assert.Equal(3, fixture.Sink.TransitionAttempts);
        Assert.Equal(1, fixture.Sink.SuccessfulTransitions);
        fixture.Sink.AssertSanitizedDiagnostics();
    }

    private static Task<DockerRuntimeOperationAdmissionDecision> Fresh(DockerDaemonRuntimeOperationAdmissionGate gate) =>
        gate.CheckAsync(DockerRuntimeOperationKind.CommandDispatch, DockerRuntimeAdmissionFreshness.Fresh).WaitAsync(Timeout);

    private static async Task<DockerRuntimeOperationAdmissionDecision[]> Wave(
        DockerDaemonRuntimeOperationAdmissionGate gate, WaveProbe probe, int wave, DockerRuntimeOperationKind operation)
    {
        var checks = Enumerable.Range(0, 32)
            .Select(_ => gate.CheckAsync(operation, DockerRuntimeAdmissionFreshness.Fresh)).ToArray();
        try
        {
            await probe.Steps[wave].Started.Task.WaitAsync(Timeout);
        }
        finally
        {
            probe.Steps[wave].Release.TrySetResult();
        }
        return await Task.WhenAll(checks).WaitAsync(Timeout);
    }

    private static DockerRuntimeOperationAdmissionDecision Expected(int status) => status switch
    {
        0 => DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-verified"),
        1 => DockerRuntimeOperationAdmissionDecision.Accepted("docker-daemon-unpinned"),
        2 => DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-identity-mismatch"),
        3 => DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-tls-peer-verification-failed"),
        4 => DockerRuntimeOperationAdmissionDecision.Denied(Unavailable),
        5 => DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-probe-timeout"),
        6 => DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-invalid-response"),
        7 => DockerRuntimeOperationAdmissionDecision.Denied("docker-daemon-invalid-configuration"),
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private sealed class Fixture : IDisposable
    {
        private readonly ILoggerFactory _factory;
        public Fixture(IDockerDaemonProbe probe, bool throwsDiagnostic)
        {
            Sink = new FaultingProvider(throwsDiagnostic);
            _factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(Sink));
            Gate = new DockerDaemonRuntimeOperationAdmissionGate(probe,
                _factory.CreateLogger<DockerDaemonRuntimeOperationAdmissionGate>());
        }
        public FaultingProvider Sink { get; }
        public DockerDaemonRuntimeOperationAdmissionGate Gate { get; }
        public void Dispose() => _factory.Dispose();
    }

    // Use the real LoggerFactory aggregation path, not a fake ILogger that bypasses it.
    private sealed class FaultingProvider(bool throwsDiagnostic) : ILoggerProvider, ILogger
    {
        private const string SensitiveMarker = "fixture-only-sensitive-provider-error";
        private int _attempts;
        private int _successes;
        private readonly List<(string Message, Exception? Exception)> _diagnostics = [];
        public bool FailTransitions { get; set; }
        public int TransitionAttempts => Volatile.Read(ref _attempts);
        public int SuccessfulTransitions => Volatile.Read(ref _successes);
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                lock (_diagnostics) _diagnostics.Add((formatter(state, exception), exception));
                if (throwsDiagnostic) throw new IOException(SensitiveMarker);
                return;
            }
            Interlocked.Increment(ref _attempts);
            if (FailTransitions) throw new IOException(SensitiveMarker);
            Interlocked.Increment(ref _successes);
        }
        public void AssertSanitizedDiagnostics()
        {
            lock (_diagnostics)
            {
                Assert.NotEmpty(_diagnostics);
                Assert.All(_diagnostics, item =>
                {
                    Assert.Null(item.Exception);
                    Assert.DoesNotContain(SensitiveMarker, item.Message, StringComparison.Ordinal);
                    Assert.Contains(typeof(AggregateException).FullName!, item.Message, StringComparison.Ordinal);
                });
            }
        }
    }

    private sealed class ImmediateProbe(DockerDaemonProbeStatus initial) : IDockerDaemonProbe
    {
        private int _status = (int)initial;
        private int _calls;
        public DockerDaemonProbeStatus Status { set => Volatile.Write(ref _status, (int)value); }
        public int CallCount => Volatile.Read(ref _calls);
        public Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new DockerDaemonProbeResult((DockerDaemonProbeStatus)Volatile.Read(ref _status)));
        }
    }

    private sealed class WaveProbe(DockerDaemonProbeStatus status) : IDockerDaemonProbe
    {
        private int _calls;
        private int _active;
        private int _overlap;
        public Step[] Steps { get; } = [new(), new(), new()];
        public int CallCount => Volatile.Read(ref _calls);
        public bool Overlapped => Volatile.Read(ref _overlap) != 0;
        public async Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            var id = Interlocked.Increment(ref _calls) - 1;
            if (id >= Steps.Length) throw new InvalidOperationException("Unexpected extra physical probe.");
            if (Interlocked.Increment(ref _active) != 1) Interlocked.Exchange(ref _overlap, 1);
            try
            {
                Assert.False(cancellationToken.CanBeCanceled);
                Steps[id].Started.TrySetResult();
                await Steps[id].Release.Task.WaitAsync(Timeout);
                return new DockerDaemonProbeResult(status);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
        public sealed class Step
        {
            public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
