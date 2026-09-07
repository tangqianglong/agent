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
public sealed class OperatorTlsMonotonicStalenessTests
{
    [Theory]
    [InlineData("status", false)]
    [InlineData("status", true)]
    [InlineData("acquire", false)]
    [InlineData("acquire", true)]
    [InlineData("reload", false)]
    [InlineData("reload", true)]
    public void StaleWindow_CannotBeExtendedByWallTime(string entryPoint, bool rollback)
    {
        using var fixture = new Fixture();
        var connection = new RecordingConnection();
        using var lease = fixture.Provider.AcquireRequiredMaterial(connection);
        var material = lease.Material;
        var initial = fixture.Provider.GetStatus();
        fixture.Pki.PublishMalformedPrivateKey();
        fixture.Clock.SetUtcNow(rollback ? fixture.Now.AddSeconds(-30) : fixture.Now);
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow - TimeSpan.FromTicks(1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, fixture.Provider.Reload());
        Assert.True(fixture.Provider.GetStatus().AcceptingNewConnections);
        Assert.Equal(0, connection.AbortCalls);
        // Failed validation must not reset the elapsed budget. Equality is stale.
        fixture.Clock.AdvanceElapsed(TimeSpan.FromTicks(1));
        if (entryPoint == "acquire")
            AssertAdmissionRejected(fixture.Provider);
        else if (entryPoint == "reload")
            Assert.Equal(AgentOperatorTlsReloadOutcome.FailedClosed, fixture.Provider.Reload());
        var stale = fixture.Provider.GetStatus();
        AssertStale(stale);
        Assert.Equal(initial.LastSuccessfulValidationUtc, stale.LastSuccessfulValidationUtc);
        Assert.Equal(1, connection.AbortCalls);
        Assert.Equal(1, stale.ActiveMaterialLeases);
        Assert.False(material.IsDisposed);
        AssertAdmissionRejected(fixture.Provider);
        lease.Dispose();
        Assert.True(material.IsDisposed);
        Assert.Equal(0, fixture.Provider.GetStatus().ActiveMaterialLeases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuccessfulRevalidation_StartsNewElapsedBudget(bool rotate)
    {
        using var fixture = new Fixture();
        var initial = fixture.Provider.GetStatus();
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow - TimeSpan.FromTicks(1));
        fixture.Clock.SetUtcNow(fixture.Now.AddSeconds(-30));
        if (rotate)
        {
            using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: fixture.Now);
            fixture.Pki.PublishFrom(replacement);
        }
        else
        {
            fixture.Pki.ChangeGenerationOnly();
        }
        Assert.Equal(rotate ? AgentOperatorTlsReloadOutcome.Rotated : AgentOperatorTlsReloadOutcome.Unchanged,
            fixture.Provider.Reload());
        Assert.Equal(initial.MaterialGeneration + (rotate ? 1 : 0), fixture.Provider.GetStatus().MaterialGeneration);
        Assert.Equal(fixture.Clock.GetUtcNow(), fixture.Provider.GetStatus().LastSuccessfulValidationUtc);
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow - TimeSpan.FromTicks(1));
        Assert.True(fixture.Provider.GetStatus().AcceptingNewConnections);
        using (var admitted = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection()))
            Assert.False(admitted.Material.IsDisposed);
        fixture.Clock.AdvanceElapsed(TimeSpan.FromTicks(1));
        AssertStale(fixture.Provider.GetStatus());
        AssertAdmissionRejected(fixture.Provider);
    }

    [Fact]
    public async Task ConcurrentDeadlineEnforcement_RetiresOnce()
    {
        using var fixture = new Fixture();
        var connection = new RecordingConnection();
        using var lease = fixture.Provider.AcquireRequiredMaterial(connection);
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow);
        await Task.WhenAll(Enumerable.Range(0, 32).Select(index => Task.Run(() =>
        {
            if (index % 2 == 0)
                AssertStale(fixture.Provider.GetStatus());
            else
                AssertAdmissionRejected(fixture.Provider);
        })));
        Assert.Equal(1, connection.AbortCalls);
        Assert.Equal(1, fixture.Provider.GetStatus().ActiveMaterialLeases);
        Assert.False(lease.Material.IsDisposed);
    }

    [Fact]
    public void BackwardMonotonicTimestamp_FailsClosed()
    {
        using var fixture = new Fixture();
        fixture.Clock.AdvanceElapsed(TimeSpan.FromTicks(-1));
        AssertStale(fixture.Provider.GetStatus());
        AssertAdmissionRejected(fixture.Provider);
    }

    [Fact]
    public void ForwardUtcStaleDeadline_StillEnforced()
    {
        using var fixture = new Fixture();
        // Existing fail-closed wall-time checks must not be replaced by elapsed time.
        fixture.Clock.SetUtcNow(fixture.Now + fixture.StaleWindow);
        AssertStale(fixture.Provider.GetStatus());
        AssertAdmissionRejected(fixture.Provider);
    }

    [Fact]
    public void UtcCertificateExpiration_RemainsAuthoritative()
    {
        using var fixture = new Fixture();
        var expiry = fixture.Provider.GetStatus().EarliestNotAfterUtc;
        Assert.NotNull(expiry);
        fixture.Clock.SetUtcNow(expiry.Value);
        var status = fixture.Provider.GetStatus();
        Assert.False(status.AcceptingNewConnections);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Expired, status.FailureReason);
        AssertAdmissionRejected(fixture.Provider);
    }

    [Fact]
    public async Task Readiness_ReportsElapsedStalenessWithoutUtcProgress()
    {
        using var fixture = new Fixture();
        var health = new AgentOperatorTlsMaterialHealthCheck(fixture.Options, fixture.Provider, fixture.Clock);
        Assert.Equal(HealthStatus.Healthy, (await health.CheckHealthAsync(new HealthCheckContext())).Status);
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow);
        var result = await health.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("Stale", result.Data["failureReason"]);
        Assert.Equal(false, result.Data["acceptingNewConnections"]);
        Assert.Null(result.Exception);
    }

    private static void AssertStale(AgentOperatorTlsMaterialStatus status)
    {
        Assert.False(status.AcceptingNewConnections);
        Assert.False(status.HasActiveMaterial);
        Assert.False(status.LastReloadSucceeded);
        Assert.Equal(AgentOperatorTlsMaterialFailureReason.Stale, status.FailureReason);
    }

    private static void AssertAdmissionRejected(AgentOperatorTlsMaterialProvider provider)
    {
        var error = Assert.Throws<AuthenticationException>(() =>
        {
            // Dispose an unexpectedly admitted lease too, so the red oracle cannot leak it.
            using var unexpected = provider.AcquireRequiredMaterial(new RecordingConnection());
        });
        Assert.Equal("The operator TLS listener is not accepting new connections.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Empty(error.Data);
    }

    private sealed class DualClock(DateTimeOffset initial) : TimeProvider
    {
        private long _utcTicks = initial.UtcTicks;
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void AdvanceElapsed(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
        public void SetUtcNow(DateTimeOffset now) => Interlocked.Exchange(ref _utcTicks, now.UtcTicks);
    }

    private sealed class RecordingConnection : DefaultConnectionContext
    {
        private int _abortCalls;
        public int AbortCalls => Volatile.Read(ref _abortCalls);
        public override void Abort(ConnectionAbortedException abortReason) => Interlocked.Increment(ref _abortCalls);
    }

    private sealed class Fixture : IDisposable
    {
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public TemporaryOperatorPkiMaterial Pki { get; }
        public AgentOperatorListenerOptions Options { get; }
        public DualClock Clock { get; }
        public AgentOperatorTlsRotationMetrics Metrics { get; }
        public AgentOperatorTlsMaterialProvider Provider { get; }
        public TimeSpan StaleWindow => TimeSpan.FromSeconds(Options.MaximumStaleDurationSeconds);

        public Fixture()
        {
            Pki = TemporaryOperatorPkiMaterial.Create(referenceNow: Now);
            Options = Pki.CreateOptions(18080, 18443);
            Clock = new DualClock(Now);
            Metrics = new AgentOperatorTlsRotationMetrics();
            Provider = new AgentOperatorTlsMaterialProvider(Options, Clock, Metrics,
                NullLogger<AgentOperatorTlsMaterialProvider>.Instance);
            Provider.InitializeRequired();
        }

        public void Dispose()
        {
            Provider.Dispose();
            Metrics.Dispose();
            Pki.Dispose();
        }
    }
}
