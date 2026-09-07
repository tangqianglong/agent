using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Authentication;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class AgentOperatorTlsRotationTests
{
    [Fact]
    public void Provider_InitializesAndReportsAcceptingMaterial()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);

        provider.InitializeRequired();

        var status = provider.GetStatus();
        Assert.True(status.AcceptingNewConnections);
        Assert.True(status.HasActiveMaterial);
        Assert.True(status.LastReloadSucceeded);
        Assert.Equal(1, status.MaterialGeneration);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.None, status.FailureReason);
        Assert.Equal(0, status.ConsecutiveReloadFailures);
    }

    [Fact]
    public void SameIdentityWithNewSourceMarker_RefreshesValidationWithoutReplacingGeneration()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var initial = provider.GetStatus();

        clock.Advance(TimeSpan.FromSeconds(30));
        pki.ChangeGenerationOnly();
        var outcome = provider.Reload();

        var refreshed = provider.GetStatus();
        Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, outcome);
        Assert.Equal(initial.MaterialGeneration, refreshed.MaterialGeneration);
        Assert.Equal(clock.GetUtcNow(), refreshed.LastSuccessfulValidationUtc);
        Assert.True(refreshed.AcceptingNewConnections);
        Assert.Equal(0, refreshed.ConsecutiveReloadFailures);
    }

    [Fact]
    public void Rotation_AbortsRetiredConnectionAndDefersDisposalUntilLeaseRelease()
    {
        var now = DateTimeOffset.UtcNow;
        using var active = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(active);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var retiredConnection = new RecordingConnectionContext();
        var retiredLease = provider.AcquireRequiredMaterial(retiredConnection);
        var retiredMaterial = retiredLease.Material;

        active.PublishFrom(replacement);
        var outcome = provider.Reload();

        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, outcome);
        Assert.True(retiredConnection.Aborted);
        Assert.False(retiredMaterial.IsDisposed);
        Assert.Equal(2, provider.GetStatus().MaterialGeneration);

        using (var currentLease = provider.AcquireRequiredMaterial(new RecordingConnectionContext()))
        {
            Assert.NotEqual(retiredMaterial.IdentitySha256, currentLease.Material.IdentitySha256);
        }

        retiredLease.Dispose();
        Assert.True(retiredMaterial.IsDisposed);
        Assert.Equal(0, provider.GetStatus().ActiveMaterialLeases);
    }

    [Fact]
    public void MalformedUpdate_RetainsLastKnownGoodInsideBoundedStaleWindow()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        using var initialLease = provider.AcquireRequiredMaterial(new RecordingConnectionContext());
        var identity = initialLease.Material.IdentitySha256;

        clock.Advance(TimeSpan.FromSeconds(30));
        pki.PublishMalformedPrivateKey();
        var outcome = provider.Reload();

        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, outcome);
        var status = provider.GetStatus();
        Assert.True(status.AcceptingNewConnections);
        Assert.False(status.LastReloadSucceeded);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.ReloadFailed, status.FailureReason);
        Assert.Equal(1, status.ConsecutiveReloadFailures);
        using var retainedLease = provider.AcquireRequiredMaterial(new RecordingConnectionContext());
        Assert.Equal(identity, retainedLease.Material.IdentitySha256);
    }

    [Fact]
    public void InvalidMaterialBeyondStaleDeadline_FailsClosedAndAbortsLeases()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var connection = new RecordingConnectionContext();
        using var lease = provider.AcquireRequiredMaterial(connection);
        pki.PublishMalformedPrivateKey();
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, provider.Reload());

        clock.Advance(TimeSpan.FromSeconds(options.MaximumStaleDurationSeconds + 1));
        var status = provider.GetStatus();

        Assert.False(status.AcceptingNewConnections);
        Assert.False(status.HasActiveMaterial);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Stale, status.FailureReason);
        Assert.True(connection.Aborted);
        Assert.Throws<AuthenticationException>(() =>
            provider.AcquireRequiredMaterial(new RecordingConnectionContext()));
    }

    [Fact]
    public void CertificateExpiry_FailsClosedEvenAfterRecentSuccessfulValidation()
    {
        var initialNow = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: initialNow);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(initialNow);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var expiry = Assert.IsType<DateTimeOffset>(provider.GetStatus().EarliestNotAfterUtc);

        clock.SetUtcNow(expiry - TimeSpan.FromSeconds(30));
        pki.ChangeGenerationOnly();
        Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, provider.Reload());
        var connection = new RecordingConnectionContext();
        using var lease = provider.AcquireRequiredMaterial(connection);

        clock.SetUtcNow(expiry + TimeSpan.FromSeconds(1));
        var status = provider.GetStatus();

        Assert.False(status.AcceptingNewConnections);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Expired, status.FailureReason);
        Assert.True(connection.Aborted);
    }

    [Fact]
    public async Task HealthCheck_ReportsHealthyDegradedAndUnhealthyRotationStates()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var healthCheck = new AgentOperatorTlsMaterialHealthCheck(options, provider, clock);
        var context = new HealthCheckContext();

        Assert.Equal(HealthStatus.Healthy, (await healthCheck.CheckHealthAsync(context)).Status);

        pki.PublishMalformedPrivateKey();
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, provider.Reload());
        Assert.Equal(HealthStatus.Degraded, (await healthCheck.CheckHealthAsync(context)).Status);

        clock.Advance(TimeSpan.FromSeconds(options.MaximumStaleDurationSeconds + 1));
        Assert.Equal(HealthStatus.Unhealthy, (await healthCheck.CheckHealthAsync(context)).Status);
    }

    [Fact]
    public async Task HealthCheck_WarnsBeforeCertificateExpiryAndTreatsDisabledListenerAsHealthy()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        options.ExpiryWarningSeconds = AgentOperatorListenerOptions.MaximumExpiryWarningSeconds;
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var result = await new AgentOperatorTlsMaterialHealthCheck(options, provider, clock)
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Degraded, result.Status);

        var disabledOptions = new AgentOperatorListenerOptions();
        using var disabledMetrics = new AgentOperatorTlsRotationMetrics();
        using var disabledProvider = CreateProvider(disabledOptions, clock, disabledMetrics);
        var disabledResult = await new AgentOperatorTlsMaterialHealthCheck(
                disabledOptions,
                disabledProvider,
                clock)
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, disabledResult.Status);
    }

    [Fact]
    public void Metrics_ExposeFixedNamesLowCardinalityOutcomesAndCurrentGauges()
    {
        var measurements = new ConcurrentBag<MeasurementRecord>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentOperatorTlsRotationMetrics.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            var outcome = tags.ToArray()
                .FirstOrDefault(static tag => tag.Key == "outcome")
                .Value?.ToString();
            measurements.Add(new MeasurementRecord(instrument.Name, measurement, outcome));
        });
        listener.Start();

        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        pki.ChangeGenerationOnly();
        Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, provider.Reload());
        pki.PublishMalformedPrivateKey();
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, provider.Reload());
        using var lease = provider.AcquireRequiredMaterial(new RecordingConnectionContext());
        listener.RecordObservableInstruments();

        var names = measurements.Select(static measurement => measurement.Name).ToHashSet();
        Assert.Contains(AgentOperatorTlsRotationMetrics.ReloadMetricName, names);
        Assert.Contains(AgentOperatorTlsRotationMetrics.AcceptingNewConnectionsMetricName, names);
        Assert.Contains(AgentOperatorTlsRotationMetrics.SecondsUntilExpiryMetricName, names);
        Assert.Contains(AgentOperatorTlsRotationMetrics.ConsecutiveReloadFailuresMetricName, names);
        Assert.Contains(AgentOperatorTlsRotationMetrics.ActiveMaterialLeasesMetricName, names);
        Assert.Contains(measurements, static measurement => measurement.Outcome == "initialized");
        Assert.Contains(measurements, static measurement => measurement.Outcome == "unchanged");
        Assert.Contains(measurements, static measurement => measurement.Outcome == "retained_last_known_good");
        Assert.DoesNotContain(
            measurements.Where(static measurement => measurement.Outcome is not null),
            static measurement => measurement.Outcome is not (
                "initialized" or "rotated" or "unchanged" or
                "retained_last_known_good" or "failed_closed" or "disabled"));
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentOperatorTlsRotationMetrics.AcceptingNewConnectionsMetricName &&
            measurement.Value == 1);
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentOperatorTlsRotationMetrics.ConsecutiveReloadFailuresMetricName &&
            measurement.Value == 1);
        Assert.Contains(measurements, measurement =>
            measurement.Name == AgentOperatorTlsRotationMetrics.ActiveMaterialLeasesMetricName &&
            measurement.Value == 1);
    }

    [Fact]
    public async Task ConcurrentReloadAcquireAndRelease_PreservesLeaseAccounting()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        using var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();

        var leases = Task.Run(async () =>
        {
            await Parallel.ForAsync(0, 250, async (index, cancellationToken) =>
            {
                using var lease = provider.AcquireRequiredMaterial(new RecordingConnectionContext());
                _ = index;
                _ = lease.Material.IdentitySha256;
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
            });
        });
        var reloads = Task.Run(() =>
        {
            for (var index = 0; index < 40; index++)
            {
                pki.ChangeGenerationOnly();
                _ = provider.Reload();
            }
        });

        await Task.WhenAll(leases, reloads);
        pki.ChangeGenerationOnly();
        Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, provider.Reload());
        var status = provider.GetStatus();
        Assert.True(status.AcceptingNewConnections);
        Assert.Equal(0, status.ActiveMaterialLeases);
        Assert.Equal(0, status.ConsecutiveReloadFailures);
    }

    [Fact]
    public void Dispose_AbortsConnectionsRejectsNewWorkAndDisposesAfterLeaseRelease()
    {
        var now = DateTimeOffset.UtcNow;
        using var pki = TemporaryOperatorPkiMaterial.Create(referenceNow: now);
        var options = CreateOptions(pki);
        var clock = new MutableTimeProvider(now);
        using var metrics = new AgentOperatorTlsRotationMetrics();
        var provider = CreateProvider(options, clock, metrics);
        provider.InitializeRequired();
        var connection = new RecordingConnectionContext();
        var lease = provider.AcquireRequiredMaterial(connection);
        var material = lease.Material;

        provider.Dispose();

        Assert.True(connection.Aborted);
        Assert.False(material.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => provider.Reload());
        Assert.Throws<ObjectDisposedException>(() =>
            provider.AcquireRequiredMaterial(new RecordingConnectionContext()));
        lease.Dispose();
        Assert.True(material.IsDisposed);
        provider.Dispose();
    }

    private static AgentOperatorListenerOptions CreateOptions(TemporaryOperatorPkiMaterial pki)
    {
        var options = pki.CreateOptions(ReservePort(), ReservePort());
        while (options.Port == options.PublicPort)
            options.Port = ReservePort();
        return options;
    }

    private static AgentOperatorTlsMaterialProvider CreateProvider(
        AgentOperatorListenerOptions options,
        TimeProvider timeProvider,
        AgentOperatorTlsRotationMetrics metrics) =>
        new(options, timeProvider, metrics, NullLogger<AgentOperatorTlsMaterialProvider>.Instance);

    private static int ReservePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed record MeasurementRecord(string Name, long Value, string? Outcome);

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private long _utcTicks = utcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan duration) =>
            Interlocked.Add(ref _utcTicks, duration.Ticks);

        public void SetUtcNow(DateTimeOffset value) =>
            Interlocked.Exchange(ref _utcTicks, value.UtcTicks);
    }

    private sealed class RecordingConnectionContext : DefaultConnectionContext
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

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class OperatorTlsRotationCollection
{
    public const string Name = "operator-tls-rotation";
}
