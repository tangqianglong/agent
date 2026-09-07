using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Authentication;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class OperatorTlsDiagnosticFaultTests
{
    [Theory]
    [InlineData("metric")]
    [InlineData("logger")]
    [InlineData("both")]
    public void ThrowingDiagnostics_PreserveEveryReloadOutcome(string fault)
    {
        using var fixture = new Fixture(fault);
        fixture.InitializeRequired();
        Assert.Equal(1, fixture.Provider.GetStatus().MaterialGeneration);
        fixture.Pki.ChangeGenerationOnly();
        Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, fixture.Reload());
        var connection = new RecordingConnection();
        using var lease = fixture.Provider.AcquireRequiredMaterial(connection);
        var retired = lease.Material;
        using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: fixture.Clock.GetUtcNow());
        fixture.Pki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, fixture.Reload());
        Assert.True(connection.Aborted);
        Assert.False(retired.IsDisposed);
        Assert.Equal(2, fixture.Provider.GetStatus().MaterialGeneration);
        lease.Dispose();
        Assert.True(retired.IsDisposed);
        fixture.Pki.PublishMalformedPrivateKey();
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, fixture.Reload());
        Assert.True(fixture.Provider.GetStatus().AcceptingNewConnections);
        fixture.Clock.Advance(TimeSpan.FromSeconds(fixture.Options.MaximumStaleDurationSeconds + 1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.FailedClosed, fixture.Reload());
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Stale, fixture.Provider.GetStatus().FailureReason);
        Assert.Throws<AuthenticationException>(() =>
            fixture.Provider.AcquireRequiredMaterial(new RecordingConnection()));
        fixture.Pki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Initialized, fixture.Reload());
        Assert.True(fixture.Provider.GetStatus().AcceptingNewConnections);
        Assert.Equal(3, fixture.Provider.GetStatus().MaterialGeneration);
        Assert.Equal(0, fixture.Provider.GetStatus().ConsecutiveReloadFailures);
        fixture.AssertReloads("initialized", "unchanged", "rotated", "retained_last_known_good", "failed_closed", "initialized");
        Assert.Equal(new[] { LogLevel.Information, LogLevel.Warning, LogLevel.Error }, fixture.Logger.Levels.ToArray());
        Assert.Equal(3, fixture.Logger.Messages.Count);
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("logger")]
    [InlineData("both")]
    public void InvalidInitialMaterial_StillFailsClosedWithoutDiagnosticException(string fault)
    {
        using var fixture = new Fixture(fault);
        fixture.Pki.PublishMalformedPrivateKey();
        var error = Assert.Throws<InvalidOperationException>(fixture.InitializeRequired);
        Assert.Equal("The operator listener TLS material could not be initialized.", error.Message);
        var status = fixture.Provider.GetStatus();
        Assert.False(status.AcceptingNewConnections);
        Assert.False(status.HasActiveMaterial);
        Assert.False(status.LastReloadSucceeded);
        Assert.Equal(1, status.ConsecutiveReloadFailures);
        Assert.Equal(0, status.MaterialGeneration);
        Assert.Throws<AuthenticationException>(() =>
            fixture.Provider.AcquireRequiredMaterial(new RecordingConnection()));
        fixture.AssertReloads("failed_closed");
        Assert.Equal(new[] { LogLevel.Error }, fixture.Logger.Levels.ToArray());
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("logger")]
    [InlineData("both")]
    public void ExpiredMaterial_AbortsAndRetainsLeaseUntilReleaseDespiteDiagnosticFault(string fault)
    {
        using var fixture = new Fixture(fault);
        fixture.InitializeRequired();
        var connection = new RecordingConnection();
        using var lease = fixture.Provider.AcquireRequiredMaterial(connection);
        var material = lease.Material;
        fixture.Clock.SetUtcNow(fixture.Provider.GetStatus().EarliestNotAfterUtc!.Value.AddSeconds(1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.FailedClosed, fixture.Reload());
        Assert.True(connection.Aborted);
        Assert.False(material.IsDisposed);
        var status = fixture.Provider.GetStatus();
        Assert.False(status.AcceptingNewConnections);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Expired, status.FailureReason);
        Assert.Throws<AuthenticationException>(() =>
            fixture.Provider.AcquireRequiredMaterial(new RecordingConnection()));
        lease.Dispose();
        Assert.True(material.IsDisposed);
        Assert.Equal(0, fixture.Provider.GetStatus().ActiveMaterialLeases);
        fixture.AssertReloads("initialized", "failed_closed");
        Assert.Equal(new[] { LogLevel.Error }, fixture.Logger.Levels.ToArray());
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("logger")]
    [InlineData("both")]
    public async Task RealReloadService_DiagnosticFaultDoesNotStopHostOrSubsequentTicks(string fault)
    {
        using var fixture = new Fixture(fault);
        fixture.Armed = false;
        fixture.InitializeRequired();
        fixture.Pki.PublishMalformedPrivateKey();
        fixture.Armed = true;
        using var host = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton(fixture.Options);
                services.AddSingleton<TimeProvider>(fixture.Clock);
                services.AddSingleton(fixture.Provider);
                services.AddHostedService<AgentOperatorTlsMaterialReloadService>();
            }).Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        // Keep the framework's StopHost exception policy; never make the test pass by ignoring faults.
        Assert.Equal(BackgroundServiceExceptionBehavior.StopHost,
            host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>()
                .Value.BackgroundServiceExceptionBehavior);
        await host.StartAsync();
        try
        {
            await fixture.Logger.ThirdLog.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.True(fixture.Provider.GetStatus().ConsecutiveReloadFailures >= 3);
            fixture.AssertReloadCountAtLeast(4);
            // No publisher race: the files stay malformed while the host is running.
            // After the stale deadline, a real later timer tick must close acceptance as usual.
            fixture.Clock.Advance(TimeSpan.FromSeconds(fixture.Options.MaximumStaleDurationSeconds + 1));
            await fixture.Logger.FailedClosed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.Equal(AgentOperatorTlsMaterialFailureReason.Stale, fixture.Provider.GetStatus().FailureReason);
            Assert.Throws<AuthenticationException>(() =>
                fixture.Provider.AcquireRequiredMaterial(new RecordingConnection()));
        }
        finally
        {
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        Assert.True(lifetime.ApplicationStopped.IsCancellationRequested);
        fixture.Armed = false;
        using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: fixture.Clock.GetUtcNow());
        fixture.Pki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Initialized, fixture.Reload());
    }

    [Theory]
    [InlineData("metric")]
    [InlineData("logger")]
    [InlineData("both")]
    public void CallbackCancellation_IsNotTlsReloadCancellation(string fault)
    {
        using var fixture = new Fixture(fault) { CancellationFault = true };
        fixture.InitializeRequired();
        fixture.Pki.PublishMalformedPrivateKey();
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, fixture.Reload());
        Assert.True(fixture.Provider.GetStatus().AcceptingNewConnections);
        fixture.AssertReloads("initialized", "retained_last_known_good");
        Assert.Equal(new[] { LogLevel.Warning }, fixture.Logger.Levels.ToArray());
    }

    [Fact]
    public void DisabledAndDisposedProvider_DoNotDispatchOrSwallowLifecycleErrors()
    {
        using var fixture = new Fixture("both");
        fixture.Options.Enabled = false;
        Assert.Equal(AgentOperatorTlsReloadOutcome.Disabled, fixture.Reload());
        fixture.InitializeRequired();
        fixture.AssertReloads();
        Assert.Empty(fixture.Logger.Messages);
        fixture.Options.Enabled = true;
        fixture.Provider.Dispose();
        Assert.Throws<ObjectDisposedException>(() => fixture.Reload());
        Assert.Throws<ObjectDisposedException>(() =>
            fixture.Provider.AcquireRequiredMaterial(new RecordingConnection()));
        fixture.AssertReloads();
        Assert.Empty(fixture.Logger.Messages);
    }

    [Fact]
    public void HealthyDiagnostics_KeepCumulativeFixedLabelsAndOriginalLogMessages()
    {
        using var fixture = new Fixture("none");
        fixture.InitializeRequired();
        using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: fixture.Clock.GetUtcNow());
        fixture.Pki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, fixture.Reload());
        fixture.Pki.PublishMalformedPrivateKey();
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, fixture.Reload());
        fixture.Clock.Advance(TimeSpan.FromSeconds(fixture.Options.MaximumStaleDurationSeconds + 1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.FailedClosed, fixture.Reload());
        Assert.Equal(new[]
        {
            "Activated operator TLS material generation 2 and retired superseded connections.",
            "Operator TLS material reload failed; retaining the last-known-good generation inside the bounded stale window.",
            "Operator TLS material reload failed closed; new operator TLS connections are rejected."
        }, fixture.Logger.Messages.ToArray());
        fixture.AssertReloads("initialized", "rotated", "retained_last_known_good", "failed_closed");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _fault;
        private readonly MeterListener _listener;
        private readonly AgentOperatorTlsRotationMetrics _metrics;
        private volatile bool _armed = true;
        public bool Armed { get => _armed; set => _armed = value; }
        public bool CancellationFault { get; init; }
        private readonly Dictionary<string, long> _snapshot = new();
        private bool _metricFaultEnabled = true;
        private int _metricCallbacks;
        public MutableClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public TemporaryOperatorPkiMaterial Pki { get; }
        public AgentOperatorListenerOptions Options { get; }
        public RecordingLogger Logger { get; }
        public AgentOperatorTlsMaterialProvider Provider { get; }

        public Fixture(string fault)
        {
            _fault = fault;
            Pki = TemporaryOperatorPkiMaterial.Create(referenceNow: Clock.GetUtcNow());
            Options = Pki.CreateOptions(18080, 18443);
            Options.ReloadIntervalSeconds = 1;
            Logger = new RecordingLogger(this);
            _listener = new MeterListener();
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == AgentOperatorTlsRotationMetrics.MeterName &&
                    instrument.Name == AgentOperatorTlsRotationMetrics.ReloadMetricName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                Assert.True(value >= 0);
                Interlocked.Increment(ref _metricCallbacks);
                var tag = Assert.Single(tags.ToArray());
                Assert.Equal("outcome", tag.Key);
                _snapshot[Assert.IsType<string>(tag.Value)] = value;
                if (_metricFaultEnabled) ThrowIfArmed("metric");
            });
            _listener.Start();
            _metrics = new AgentOperatorTlsRotationMetrics();
            Provider = new AgentOperatorTlsMaterialProvider(Options, Clock, _metrics, Logger);
        }

        public void AssertReloads(params string[] outcomes)
        {
            var snapshot = CollectReloads();
            var expected = outcomes.GroupBy(static outcome => outcome)
                .ToDictionary(static group => group.Key, static group => (long)group.Count());
            Assert.Equal(expected.OrderBy(static pair => pair.Key),
                snapshot.Where(static pair => pair.Value != 0).OrderBy(static pair => pair.Key));
        }

        public void AssertReloadCountAtLeast(long count) =>
            Assert.True(CollectReloads().Values.Sum() >= count);

        private Dictionary<string, long> CollectReloads()
        {
            var callbacks = _metricCallbacks;
            if (Armed && _fault is "metric" or "both")
            {
                var exception = Assert.Throws<AggregateException>(_listener.RecordObservableInstruments);
                Assert.Single(exception.InnerExceptions);
                Assert.Equal(CancellationFault ? typeof(OperationCanceledException) : typeof(InvalidOperationException),
                    exception.InnerExceptions[0].GetType());
            }
            else
            {
                _listener.RecordObservableInstruments();
            }
            Assert.True(_metricCallbacks > callbacks);
            _metricFaultEnabled = false;
            try
            {
                _snapshot.Clear();
                _listener.RecordObservableInstruments();
                Assert.Equal(6, _snapshot.Count);
                return new Dictionary<string, long>(_snapshot);
            }
            finally { _metricFaultEnabled = true; }
        }

        public void ThrowIfArmed(string plane)
        {
            if (!Armed || (_fault != plane && _fault != "both")) return;
            if (CancellationFault) throw new OperationCanceledException("diagnostic callback cancellation");
            throw new InvalidOperationException("diagnostic callback failure");
        }

        public void InitializeRequired()
        {
            try { Provider.InitializeRequired(); }
            finally { DrainLogs(); }
        }

        public AgentOperatorTlsReloadOutcome Reload()
        {
            try { return Provider.Reload(); }
            finally { DrainLogs(); }
        }

        private void DrainLogs() => Assert.True(SpinWait.SpinUntil(
            () => _metrics.DiagnosticLogs.Active == 0, TimeSpan.FromSeconds(5)),
            "The diagnostic callback must physically settle before inspecting its log output.");

        public void Dispose()
        {
            DrainLogs();
            Provider.Dispose();
            _metrics.Dispose();
            _listener.Dispose();
            Pki.Dispose();
        }
    }

    private sealed class RecordingLogger(Fixture fixture) : ILogger<AgentOperatorTlsMaterialProvider>
    {
        public ConcurrentQueue<LogLevel> Levels { get; } = new();
        public ConcurrentQueue<string> Messages { get; } = new();
        public TaskCompletionSource ThirdLog { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FailedClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Levels.Enqueue(logLevel);
            Messages.Enqueue(formatter(state, exception));
            if (Messages.Count >= 3) ThirdLog.TrySetResult();
            if (logLevel == LogLevel.Error) FailedClosed.TrySetResult();
            fixture.ThrowIfArmed("logger");
        }
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private long _ticks = now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
        public void SetUtcNow(DateTimeOffset now) => Interlocked.Exchange(ref _ticks, now.UtcTicks);
    }

    private sealed class RecordingConnection : DefaultConnectionContext
    {
        private int _aborted;
        public bool Aborted => Volatile.Read(ref _aborted) != 0;
        public override void Abort(ConnectionAbortedException abortReason)
        {
            Interlocked.Exchange(ref _aborted, 1);
            base.Abort(abortReason);
        }
    }
}
