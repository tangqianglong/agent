using System.Diagnostics.Metrics;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class DockerAdmissionInputValidationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(15);

    public static TheoryData<bool, bool, int, bool> InvalidInputs
    {
        get
        {
            var cases = new TheoryData<bool, bool, int, bool>();
            foreach (var bypass in new[] { false, true })
                foreach (var operation in new[] { false, true })
                    foreach (var invalid in new[] { int.MinValue, -1, operation ? 6 : 2, int.MaxValue })
                        foreach (var warm in new[] { false, true })
                            cases.Add(bypass, operation, invalid, warm);
            return cases;
        }
    }

    public static TheoryData<bool, int, int> KnownInputs
    {
        get
        {
            var cases = new TheoryData<bool, int, int>();
            foreach (var bypass in new[] { false, true })
                foreach (var operation in Enumerable.Range(0, 6))
                    foreach (var freshness in Enumerable.Range(0, 2))
                        cases.Add(bypass, operation, freshness);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public Task UnknownInput_IsRejectedBeforeCacheProbeAndDiagnostics(
        bool bypass,
        bool invalidOperation,
        int invalid,
        bool warmCache) =>
        AssertInvalidAsync(
            bypass,
            invalidOperation ? (DockerRuntimeOperationKind)invalid : DockerRuntimeOperationKind.CommandDispatch,
            invalidOperation ? DockerRuntimeAdmissionFreshness.Cached : (DockerRuntimeAdmissionFreshness)invalid,
            invalidOperation ? "operation" : "freshness",
            invalid,
            warmCache);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BothUnknown_OperationValidationPrecedesFreshness(bool bypass) =>
        AssertInvalidAsync(bypass, (DockerRuntimeOperationKind)6, (DockerRuntimeAdmissionFreshness)2,
            "operation", 6, warmCache: false);

    private async Task AssertInvalidAsync(
        bool bypass,
        DockerRuntimeOperationKind operation,
        DockerRuntimeAdmissionFreshness freshness,
        string parameter,
        int invalid,
        bool warmCache)
    {
        using var fixture = new Fixture(bypass);
        using var metrics = new DenialMetrics();
        try
        {
            if (warmCache)
                Assert.True((await fixture.Gate.CheckAsync(
                    DockerRuntimeOperationKind.CommandDispatch,
                    DockerRuntimeAdmissionFreshness.Fresh)).CanExecute);

            var beforeProbes = fixture.Probe.CallCount;
            var beforeLogs = fixture.Logger.CallCount;
            var beforeMetrics = metrics.CallCount;
            // This is a test-only ceiling on the old repeated-probe loop, not a product timeout.
            fixture.Probe.StopOnCall = beforeProbes + 3;
            var error = await Record.ExceptionAsync(() => fixture.Gate.CheckAsync(
                operation, freshness, fixture.InvalidCancellation.Token));
            var extraProbes = fixture.Probe.CallCount - beforeProbes;
            output.WriteLine($"bypass={bypass}; parameter={parameter}; invalid={invalid}; warm={warmCache}; " +
                $"error={error?.GetType().Name ?? "none"}; extra_probes={extraProbes}");

            Assert.True(error is ArgumentOutOfRangeException,
                "invalid admission input was not rejected with ArgumentOutOfRangeException");
            var argument = Assert.IsType<ArgumentOutOfRangeException>(error);
            Assert.Equal(parameter, argument.ParamName);
            Assert.Equal(invalid, Convert.ToInt32(argument.ActualValue));
            Assert.StartsWith(parameter == "operation"
                ? "Unknown Docker runtime operation."
                : "Unknown Docker runtime admission freshness.", argument.Message);
            Assert.Equal(0, extraProbes);
            Assert.Equal(beforeLogs, fixture.Logger.CallCount);
            Assert.Equal(beforeMetrics, metrics.CallCount);
            Assert.False(fixture.InvalidCancellation.IsCancellationRequested);
        }
        finally
        {
            // A cancelled waiter is not proof of probe settlement. A fresh valid request must also
            // finish after the controlled probe is released, including on the failing baseline.
            await fixture.SettleAsync();
        }
    }

    [Theory]
    [MemberData(nameof(KnownInputs))]
    public async Task EverySupportedPair_PreservesExistingAdmission(
        bool bypass, int operation, int freshness)
    {
        using var fixture = new Fixture(bypass);
        try
        {
            var decision = await fixture.Gate.CheckAsync(
                (DockerRuntimeOperationKind)operation,
                (DockerRuntimeAdmissionFreshness)freshness,
                CancellationToken.None);
            Assert.True(decision.CanExecute);
            Assert.Equal(bypass ? "docker-runtime-admission-not-required" : "docker-daemon-verified",
                decision.Reason);
            Assert.Equal(bypass ? 0 : 1, fixture.Probe.CallCount);
            Assert.False(fixture.Probe.SawCancelableToken);
        }
        finally
        {
            await fixture.SettleAsync();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreCanceledCaller_KeepsOriginalTokenAndPrecedesValidation(
        bool bypass, bool invalidInput)
    {
        using var fixture = new Fixture(bypass);
        fixture.InvalidCancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Gate.CheckAsync(
            invalidInput ? (DockerRuntimeOperationKind)6 : DockerRuntimeOperationKind.CommandDispatch,
            invalidInput ? (DockerRuntimeAdmissionFreshness)2 : DockerRuntimeAdmissionFreshness.Fresh,
            fixture.InvalidCancellation.Token));
        Assert.Equal(fixture.InvalidCancellation.Token, error.CancellationToken);
        Assert.Equal(0, fixture.Probe.CallCount);
        Assert.Equal(0, fixture.Logger.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownInput_DoesNotJoinExistingPhysicalProbe(bool invalidOperation)
    {
        using var fixture = new Fixture(bypass: false, blockFirst: true);
        var known = fixture.Gate.CheckAsync(
            DockerRuntimeOperationKind.CommandDispatch, DockerRuntimeAdmissionFreshness.Fresh);
        Task<DockerRuntimeOperationAdmissionDecision>? invalid = null;
        Exception? error = null;
        var completedBeforeRelease = false;
        try
        {
            await fixture.Probe.Started.Task.WaitAsync(ObservationTimeout);
            fixture.Probe.StopOnCall = 3;
            invalid = fixture.Gate.CheckAsync(
                invalidOperation ? (DockerRuntimeOperationKind)6 : DockerRuntimeOperationKind.CommandDispatch,
                invalidOperation ? DockerRuntimeAdmissionFreshness.Fresh : (DockerRuntimeAdmissionFreshness)2,
                fixture.InvalidCancellation.Token);
            completedBeforeRelease = invalid.IsCompleted;
        }
        finally
        {
            fixture.Probe.Release.TrySetResult();
            Assert.True((await known).CanExecute);
            if (invalid is not null)
                error = await Record.ExceptionAsync(() => invalid);
            await fixture.SettleAsync();
        }

        output.WriteLine($"invalidOperation={invalidOperation}; completed_before_release={completedBeforeRelease}");
        Assert.True(completedBeforeRelease, "invalid admission input joined an in-flight probe");
        var argument = Assert.IsType<ArgumentOutOfRangeException>(error);
        Assert.Equal(invalidOperation ? "operation" : "freshness", argument.ParamName);
        Assert.Equal(invalidOperation ? 6 : 2, Convert.ToInt32(argument.ActualValue));
        Assert.False(fixture.InvalidCancellation.IsCancellationRequested);
        Assert.False(fixture.Probe.SawCancelableToken);
    }

    [Fact]
    public void SupportedPairMatrix_CoversAllDeclaredEnumValues()
    {
        Assert.Equal(Enumerable.Range(0, 6), Enum.GetValues<DockerRuntimeOperationKind>().Select(v => (int)v));
        Assert.Equal(Enumerable.Range(0, 2), Enum.GetValues<DockerRuntimeAdmissionFreshness>().Select(v => (int)v));
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(bool bypass, bool blockFirst = false)
        {
            Probe = new CountingProbe(InvalidCancellation, blockFirst);
            Gate = bypass
                ? AllowAllDockerRuntimeOperationAdmissionGate.Instance
                : new DockerDaemonRuntimeOperationAdmissionGate(Probe, Logger);
        }

        public CancellationTokenSource InvalidCancellation { get; } = new();
        public CountingLogger Logger { get; } = new();
        public CountingProbe Probe { get; }
        public IDockerRuntimeOperationAdmissionGate Gate { get; }

        public async Task SettleAsync()
        {
            Probe.Release.TrySetResult();
            var valid = await Gate.CheckAsync(
                DockerRuntimeOperationKind.CommandDispatch,
                DockerRuntimeAdmissionFreshness.Fresh,
                CancellationToken.None);
            Assert.True(valid.CanExecute);
            Assert.False(Probe.SawCancelableToken);
        }

        public void Dispose() => InvalidCancellation.Dispose();
    }

    private sealed class CountingProbe(CancellationTokenSource invalidCancellation, bool blockFirst)
        : IDockerDaemonProbe
    {
        private int _calls;
        private int _sawCancelableToken;
        public int CallCount => Volatile.Read(ref _calls);
        public int StopOnCall { get; set; } = int.MaxValue;
        public bool SawCancelableToken => Volatile.Read(ref _sawCancelableToken) != 0;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<DockerDaemonProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.CanBeCanceled)
                Interlocked.Exchange(ref _sawCancelableToken, 1);
            var call = Interlocked.Increment(ref _calls);
            Started.TrySetResult();
            if (blockFirst && call == 1)
                await Release.Task.ConfigureAwait(false);
            if (call == StopOnCall)
                invalidCancellation.Cancel();
            return new DockerDaemonProbeResult(DockerDaemonProbeStatus.Verified);
        }
    }

    private sealed class CountingLogger : ILogger<DockerDaemonRuntimeOperationAdmissionGate>
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Interlocked.Increment(ref _calls);
    }

    private sealed class DenialMetrics : IDisposable
    {
        private readonly MeterListener _listener = new();
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);

        public DenialMetrics()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentDiagnostics.SourceName &&
                    instrument.Name == AgentDiagnostics.DockerRuntimeOperationAdmissionDenied.Name)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref _calls));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }
}
