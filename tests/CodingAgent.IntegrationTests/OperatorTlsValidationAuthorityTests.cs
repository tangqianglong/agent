using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class OperatorTlsValidationAuthorityTests
{
    [Theory]
    [InlineData("valid", true)]
    [InlineData("chain-errors", true)]
    [InlineData("missing", false)]
    [InlineData("untrusted", false)]
    [InlineData("expired", false)]
    [InlineData("wrong-eku", false)]
    [InlineData("missing-signature", false)]
    [InlineData("name-error", false)]
    public void CurrentLeasePreservesCertificatePolicy(string profile, bool expected)
    {
        using var fixture = new Fixture();
        using var lease = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection());
        var certificate = profile switch
        {
            "missing" => null,
            "untrusted" => fixture.Pki.UntrustedClientCertificate,
            "expired" => fixture.Pki.ExpiredClientCertificate,
            "wrong-eku" => fixture.Pki.WrongEkuClientCertificate,
            "missing-signature" => fixture.Pki.MissingDigitalSignatureClientCertificate,
            _ => fixture.Pki.TrustedClientCertificate
        };
        var errors = profile switch
        {
            "chain-errors" => SslPolicyErrors.RemoteCertificateChainErrors,
            "name-error" => SslPolicyErrors.RemoteCertificateNameMismatch,
            _ => SslPolicyErrors.None
        };

        Assert.Equal(expected, lease.ValidateClientCertificate(certificate, null, errors));
        Assert.Equal(1, fixture.Provider.GetStatus().ActiveMaterialLeases);
        Assert.False(lease.Material.IsDisposed);
    }

    [Theory]
    [InlineData("rotation")]
    [InlineData("provider-disposal")]
    [InlineData("lease-release")]
    [InlineData("elapsed-deadline")]
    [InlineData("utc-deadline")]
    [InlineData("elapsed-rollback")]
    [InlineData("server-expiry")]
    public void RetainedMaterialDoesNotConferAuthenticationAuthority(string transition)
    {
        using var fixture = new Fixture();
        var connection = new RecordingConnection();
        using var lease = fixture.Provider.AcquireRequiredMaterial(connection);
        var material = lease.Material;
        Assert.True(Validate(lease, fixture.Pki.TrustedClientCertificate));

        fixture.Transition(transition, lease);

        // No status/readiness/reload call is needed to enforce delayed timer deadlines.
        Assert.False(Validate(lease, fixture.Pki.TrustedClientCertificate));
        if (transition != "lease-release")
        {
            Assert.False(material.IsDisposed);
            Assert.Equal(1, fixture.Provider.GetStatus().ActiveMaterialLeases);
        }
        if (transition is "rotation" or "provider-disposal")
            Assert.True(connection.AbortCalls > 0);
        lease.Dispose();
        Assert.Equal(0, fixture.Provider.GetStatus().ActiveMaterialLeases);
        if (transition != "lease-release")
            Assert.True(material.IsDisposed);
    }

    [Fact]
    public void RotationAuthenticatesOnlyCurrentGenerationEvenWhileOldLeaseRetainsMaterial()
    {
        using var fixture = new Fixture();
        using var previous = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection());
        using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: fixture.Now);
        fixture.Pki.PublishFrom(replacement);
        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, fixture.Provider.Reload());
        using var current = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection());

        Assert.False(Validate(previous, fixture.Pki.TrustedClientCertificate));
        Assert.False(Validate(previous, replacement.TrustedClientCertificate));
        Assert.True(Validate(current, replacement.TrustedClientCertificate));
        Assert.False(Validate(current, fixture.Pki.TrustedClientCertificate));
        Assert.False(previous.Material.IsDisposed);
        previous.Dispose();
        Assert.True(previous.Material.IsDisposed);
        Assert.True(Validate(current, replacement.TrustedClientCertificate));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastKnownGoodAllowsOnlyRemainingBudgetDespiteFrozenOrRolledBackUtc(bool rollback)
    {
        using var fixture = new Fixture();
        using var lease = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection());
        fixture.Pki.PublishMalformedPrivateKey();
        fixture.Clock.SetUtcNow(rollback ? fixture.Now.AddSeconds(-30) : fixture.Now);
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow - TimeSpan.FromTicks(1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, fixture.Provider.Reload());
        Assert.True(Validate(lease, fixture.Pki.TrustedClientCertificate));
        fixture.Clock.AdvanceElapsed(TimeSpan.FromTicks(1));
        Assert.False(Validate(lease, fixture.Pki.TrustedClientCertificate));
        Assert.False(lease.Material.IsDisposed);
    }

    [Fact]
    public void UnchangedSuccessfulRefreshPreservesLeaseAndStartsNewBudget()
    {
        using var fixture = new Fixture();
        using var lease = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection());
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow - TimeSpan.FromTicks(1));
        Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, fixture.Provider.Reload());
        fixture.Clock.AdvanceElapsed(fixture.StaleWindow - TimeSpan.FromTicks(1));
        Assert.True(Validate(lease, fixture.Pki.TrustedClientCertificate));
        fixture.Clock.AdvanceElapsed(TimeSpan.FromTicks(1));
        Assert.False(Validate(lease, fixture.Pki.TrustedClientCertificate));
    }

    [Theory]
    [InlineData("rotation", false)]
    [InlineData("provider-disposal", false)]
    [InlineData("lease-release", false)]
    [InlineData("rotation-and-release", false)]
    [InlineData("disposal-and-release", false)]
    [InlineData("elapsed-deadline", false)]
    [InlineData("utc-deadline", false)]
    [InlineData("elapsed-rollback", false)]
    [InlineData("server-expiry", false)]
    [InlineData("unchanged-refresh", true)]
    [InlineData("failed-refresh", true)]
    public async Task CompletionRechecksAuthorityWithoutHoldingStateLockOrReleasingValidationCustody(
        string transition, bool expected)
    {
        using var fixture = new Fixture();
        using var lease = fixture.Provider.AcquireRequiredMaterial(new RecordingConnection());
        var material = lease.Material;
        // First clock read admits validation; second read is the completion authority boundary.
        // Block only this worker's clock, not reload/status calls on other threads.
        var validation = Task.Run(() =>
        {
            fixture.Clock.BlockSecondReadOnCurrentThread();
            return Validate(lease, fixture.Pki.TrustedClientCertificate);
        });
        try
        {
            var observed = await Task.WhenAny(fixture.Clock.CompletionRead.Task, validation)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(fixture.Clock.CompletionRead.Task, observed);
            Assert.False(validation.IsCompleted);
            // If validation held the provider state lock this bounded transition would deadlock.
            await Task.Run(() => fixture.Transition(transition, lease)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(material.IsDisposed);
            var status = await Task.Run(fixture.Provider.GetStatus).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(transition is "lease-release" or "rotation-and-release" or "disposal-and-release" ? 0 : 1,
                status.ActiveMaterialLeases);
            Assert.False(material.IsDisposed);
            fixture.Clock.ReleaseCompletionRead.Set();
            Assert.Equal(expected, await validation.WaitAsync(TimeSpan.FromSeconds(10)));
            if (transition is "rotation-and-release" or "disposal-and-release")
                Assert.True(material.IsDisposed);
            lease.Dispose();
            Assert.Equal(0, fixture.Provider.GetStatus().ActiveMaterialLeases);
            if (!expected && transition != "lease-release")
                Assert.True(material.IsDisposed);
        }
        finally
        {
            fixture.Clock.ReleaseCompletionRead.Set();
            await validation.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static bool Validate(
        AgentOperatorTlsMaterialProvider.AgentOperatorTlsMaterialLease lease,
        X509Certificate2 certificate) =>
        lease.ValidateClientCertificate(certificate, null, SslPolicyErrors.None);

    private sealed class BoundaryClock(DateTimeOffset initial) : TimeProvider, IDisposable
    {
        private long _utcTicks = initial.UtcTicks;
        private long _timestamp;
        private int _workerId;
        private int _workerReads;
        public TaskCompletionSource CompletionRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseCompletionRead { get; } = new(false);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public override DateTimeOffset GetUtcNow()
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref _workerId) &&
                Interlocked.Increment(ref _workerReads) == 2)
            {
                CompletionRead.TrySetResult();
                if (!ReleaseCompletionRead.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Test did not release the TLS validation completion clock.");
            }
            return new DateTimeOffset(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        }

        public void BlockSecondReadOnCurrentThread() => Volatile.Write(ref _workerId, Environment.CurrentManagedThreadId);
        public void AdvanceElapsed(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
        public void SetUtcNow(DateTimeOffset now) => Interlocked.Exchange(ref _utcTicks, now.UtcTicks);
        public void Dispose() => ReleaseCompletionRead.Dispose();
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
        public BoundaryClock Clock { get; }
        public AgentOperatorTlsRotationMetrics Metrics { get; }
        public AgentOperatorTlsMaterialProvider Provider { get; }
        public TimeSpan StaleWindow => TimeSpan.FromSeconds(Options.MaximumStaleDurationSeconds);

        public Fixture()
        {
            Pki = TemporaryOperatorPkiMaterial.Create(referenceNow: Now);
            Options = Pki.CreateOptions(18080, 18443);
            Clock = new BoundaryClock(Now);
            Metrics = new AgentOperatorTlsRotationMetrics();
            Provider = new AgentOperatorTlsMaterialProvider(Options, Clock, Metrics,
                NullLogger<AgentOperatorTlsMaterialProvider>.Instance);
            Provider.InitializeRequired();
        }

        public void Transition(string transition, AgentOperatorTlsMaterialProvider.AgentOperatorTlsMaterialLease lease)
        {
            switch (transition)
            {
                case "rotation":
                case "rotation-and-release":
                    using (var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: Now))
                    {
                        Pki.PublishFrom(replacement);
                        Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, Provider.Reload());
                    }
                    if (transition == "rotation-and-release") lease.Dispose();
                    break;
                case "provider-disposal":
                case "disposal-and-release":
                    Provider.Dispose();
                    if (transition == "disposal-and-release") lease.Dispose();
                    break;
                case "lease-release":
                    lease.Dispose();
                    break;
                case "elapsed-deadline":
                    Clock.AdvanceElapsed(StaleWindow);
                    break;
                case "utc-deadline":
                    Clock.SetUtcNow(Now + StaleWindow);
                    break;
                case "elapsed-rollback":
                    Clock.AdvanceElapsed(TimeSpan.FromTicks(-1));
                    break;
                case "server-expiry":
                    Clock.SetUtcNow(Provider.GetStatus().EarliestNotAfterUtc!.Value);
                    break;
                case "unchanged-refresh":
                    Assert.Equal(AgentOperatorTlsReloadOutcome.Unchanged, Provider.Reload());
                    break;
                case "failed-refresh":
                    Pki.PublishMalformedPrivateKey();
                    Assert.Equal(AgentOperatorTlsReloadOutcome.RetainedLastKnownGood, Provider.Reload());
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(transition));
            }
        }

        public void Dispose()
        {
            Provider.Dispose();
            Metrics.Dispose();
            Pki.Dispose();
            Clock.Dispose();
        }
    }
}
