using System.Collections.Concurrent;
using System.Net.Security;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.IntegrationTests;

[Collection(OperatorTlsRotationCollection.Name)]
public sealed class OperatorTlsValidationCustodyTests
{
    [Theory]
    [InlineData("untrusted")]
    [InlineData("missing")]
    [InlineData("policy-error")]
    [InlineData("completion-clock-fault")]
    public void RejectionOrExceptionAlwaysSettlesPrivateValidationCustody(string failure)
    {
        using var fixture = new Fixture();
        using var lease = fixture.Provider.AcquireRequiredMaterial(new DefaultConnectionContext());
        var material = lease.Material;
        if (failure == "completion-clock-fault")
        {
            var expected = new InvalidOperationException("test-only clock failure");
            fixture.Clock.ThrowOnSecondRead(expected);
            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() =>
                lease.ValidateClientCertificate(fixture.Pki.TrustedClientCertificate, null, SslPolicyErrors.None)));
        }
        else
        {
            var certificate = failure == "missing" ? null : failure == "untrusted"
                ? fixture.Pki.UntrustedClientCertificate : fixture.Pki.TrustedClientCertificate;
            Assert.False(lease.ValidateClientCertificate(certificate, null,
                failure == "policy-error" ? SslPolicyErrors.RemoteCertificateNameMismatch : SslPolicyErrors.None));
        }
        fixture.Clock.ClearCurrentThread();
        fixture.Provider.Dispose();
        Assert.False(material.IsDisposed);
        lease.Dispose();
        Assert.True(material.IsDisposed);
        Assert.Equal(0, fixture.Provider.GetStatus().ActiveMaterialLeases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachConcurrentValidationRetainsItsOwnCustodyUntilPhysicalSettlement(bool rotate)
    {
        using var fixture = new Fixture();
        using var lease = fixture.Provider.AcquireRequiredMaterial(new DefaultConnectionContext());
        var material = lease.Material;
        using var first = new Pause();
        using var second = new Pause();
        Task<bool> Start(Pause pause) => Task.Factory.StartNew(() =>
        {
            fixture.Clock.PauseOnSecondRead(pause);
            try
            {
                return lease.ValidateClientCertificate(fixture.Pki.TrustedClientCertificate, null, SslPolicyErrors.None);
            }
            finally { fixture.Clock.ClearCurrentThread(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var firstValidation = Start(first);
        var secondValidation = Start(second);
        try
        {
            Assert.Same(first.Entered.Task,
                await Task.WhenAny(first.Entered.Task, firstValidation).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Same(second.Entered.Task,
                await Task.WhenAny(second.Entered.Task, secondValidation).WaitAsync(TimeSpan.FromSeconds(10)));
            await Task.Run(() =>
            {
                if (rotate)
                {
                    using var replacement = TemporaryOperatorPkiMaterial.Create(referenceNow: fixture.Now);
                    fixture.Pki.PublishFrom(replacement);
                    Assert.Equal(AgentOperatorTlsReloadOutcome.Rotated, fixture.Provider.Reload());
                }
                else
                {
                    fixture.Provider.Dispose();
                }
                lease.Dispose();
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(material.IsDisposed);
            Assert.Equal(0, fixture.Provider.GetStatus().ActiveMaterialLeases);

            first.Release.Set();
            Assert.False(await firstValidation.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(secondValidation.IsCompleted);
            Assert.False(material.IsDisposed);

            second.Release.Set();
            Assert.False(await secondValidation.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(material.IsDisposed);
        }
        finally
        {
            first.Release.Set();
            second.Release.Set();
            await Task.WhenAll(firstValidation, secondValidation).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class Pause : IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        public void Dispose() => Release.Dispose();
    }

    private sealed class BoundaryClock(DateTimeOffset now) : TimeProvider
    {
        private readonly ConcurrentDictionary<int, ReadBoundary> _boundaries = new();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => 0;
        public override DateTimeOffset GetUtcNow()
        {
            if (_boundaries.TryGetValue(Environment.CurrentManagedThreadId, out var boundary) &&
                Interlocked.Increment(ref boundary.Reads) == 2)
            {
                if (boundary.Error is not null) throw boundary.Error;
                boundary.Pause!.Entered.TrySetResult();
                if (!boundary.Pause.Release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Test did not settle TLS validation custody.");
            }
            return now;
        }

        public void PauseOnSecondRead(Pause pause) =>
            _boundaries[Environment.CurrentManagedThreadId] = new ReadBoundary { Pause = pause };
        public void ThrowOnSecondRead(Exception error) =>
            _boundaries[Environment.CurrentManagedThreadId] = new ReadBoundary { Error = error };
        public void ClearCurrentThread() => _boundaries.TryRemove(Environment.CurrentManagedThreadId, out _);
        private sealed class ReadBoundary
        {
            public int Reads;
            public Pause? Pause { get; init; }
            public Exception? Error { get; init; }
        }
    }

    private sealed class Fixture : IDisposable
    {
        public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        public TemporaryOperatorPkiMaterial Pki { get; }
        public BoundaryClock Clock { get; }
        public AgentOperatorTlsRotationMetrics Metrics { get; }
        public AgentOperatorTlsMaterialProvider Provider { get; }

        public Fixture()
        {
            Pki = TemporaryOperatorPkiMaterial.Create(referenceNow: Now);
            Clock = new BoundaryClock(Now);
            Metrics = new AgentOperatorTlsRotationMetrics();
            Provider = new AgentOperatorTlsMaterialProvider(Pki.CreateOptions(18080, 18443), Clock, Metrics,
                NullLogger<AgentOperatorTlsMaterialProvider>.Instance);
            Provider.InitializeRequired();
        }

        public void Dispose()
        {
            Clock.ClearCurrentThread();
            Provider.Dispose();
            Metrics.Dispose();
            Pki.Dispose();
        }
    }
}
