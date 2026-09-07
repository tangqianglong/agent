using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperReceiptAuthenticationWorkerExecutionAdmissionGateTests
{
    private static readonly DateTimeOffset NowUtc =
        new(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AuthenticationNotRequired_AcceptsWithoutInspectingAuthenticator()
    {
        var authenticator = new CountingAuthenticator(() =>
            throw new InvalidOperationException("must not inspect disabled material"));
        var gate = CreateGate(
            authenticator,
            requireAuthentication: false);

        var decision = await gate.CheckAsync();

        Assert.True(decision.CanAcceptWork);
        Assert.Equal("developer-receipt-authentication-not-required", decision.ReasonCode);
        Assert.Equal(TimeSpan.Zero, decision.RetryAfter);
        Assert.Equal(0, authenticator.RuntimeStatusReads);
    }

    [Fact]
    public async Task ReadyCapability_AcceptsNewClaims()
    {
        var authenticator = new CountingAuthenticator(() => new(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            TrustBundleSequence: 7,
            TrustBundleValidUntilUtc: NowUtc.AddDays(30)));
        var gate = CreateGate(
            authenticator,
            requireAuthentication: true);

        var decision = await gate.CheckAsync();

        Assert.True(decision.CanAcceptWork);
        Assert.Equal("developer-receipt-authentication-ready", decision.ReasonCode);
        Assert.Equal(TimeSpan.Zero, decision.RetryAfter);
        Assert.Equal(1, authenticator.RuntimeStatusReads);
    }

    [Fact]
    public async Task CapabilityAtWarningHorizon_DeniesNewClaimsBeforeActualExpiry()
    {
        var clock = new MutableTimeProvider(NowUtc);
        var authenticator = new CountingAuthenticator(() => new(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            TrustBundleSequence: 7,
            TrustBundleValidUntilUtc: NowUtc.AddDays(8)));
        var gate = CreateGate(
            authenticator,
            requireAuthentication: true,
            timeProvider: clock);

        var beforeHorizon = await gate.CheckAsync();
        clock.UtcNow = NowUtc.AddDays(1);
        var atHorizon = await gate.CheckAsync();

        Assert.True(beforeHorizon.CanAcceptWork);
        Assert.False(atHorizon.CanAcceptWork);
        Assert.Equal("developer-receipt-authentication-expiring", atHorizon.ReasonCode);
        Assert.Equal(
            DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate.DeniedRetryDelay,
            atHorizon.RetryAfter);
    }

    [Theory]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.Disabled,
        "developer-receipt-authentication-unavailable")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.TrustBundleNotYetValid,
        "developer-receipt-authentication-not-yet-valid")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.TrustBundleExpired,
        "developer-receipt-authentication-expired")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.SigningKeyInactive,
        "developer-receipt-authentication-signing-key-inactive")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated,
        "developer-receipt-authentication-signing-capacity-saturated")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering,
        "developer-receipt-authentication-signing-capacity-recovering")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
        "developer-receipt-authentication-unavailable")]
    public async Task NonReadyCapability_DeniesWithBoundedReason(
        DeveloperReceiptAuthenticationRuntimeCondition condition,
        string expectedReason)
    {
        var authenticator = new CountingAuthenticator(() => new(
            condition,
            TrustBundleSequence: 7,
            TrustBundleValidUntilUtc: NowUtc.AddDays(30)));
        var gate = CreateGate(
            authenticator,
            requireAuthentication: true);

        var decision = await gate.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal(expectedReason, decision.ReasonCode);
        Assert.Equal(
            DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate.DeniedRetryDelay,
            decision.RetryAfter);
    }

    [Fact]
    public async Task AuthenticatorFailure_DeniesWithoutExposingSensitiveDetail()
    {
        const string secret =
            "/opt/private/signing-key.pem|aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|PRIVATE KEY";
        var gate = CreateGate(
            new ThrowingAuthenticator(secret),
            requireAuthentication: true);

        var decision = await gate.CheckAsync();
        var rendered = $"{decision.ReasonCode}|{decision.RetryAfter}";

        Assert.False(decision.CanAcceptWork);
        Assert.Equal("developer-receipt-authentication-unavailable", decision.ReasonCode);
        Assert.DoesNotContain(secret, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("signing-key.pem", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', 64), rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreCanceledAdmission_PropagatesWithoutInspectingAuthenticator()
    {
        var authenticator = new CountingAuthenticator(() => new(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            TrustBundleSequence: 7,
            TrustBundleValidUntilUtc: NowUtc.AddDays(30)));
        var gate = CreateGate(
            authenticator,
            requireAuthentication: true);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            gate.CheckAsync(cancellation.Token));

        Assert.Equal(0, authenticator.RuntimeStatusReads);
    }

    [Fact]
    public async Task ReceiptDenial_ShortCircuitsLaterRuntimeGate()
    {
        var receiptGate = CreateGate(
            DisabledDeveloperReceiptAuthenticator.Instance,
            requireAuthentication: true);
        var laterGate = new CountingGate(
            WorkerExecutionAdmissionDecision.Accepted("later-gate-accepted"));
        var composite = new CompositeWorkerExecutionAdmissionGate(receiptGate, laterGate);

        var decision = await composite.CheckAsync();

        Assert.False(decision.CanAcceptWork);
        Assert.Equal("developer-receipt-authentication-unavailable", decision.ReasonCode);
        Assert.Equal(0, laterGate.Checks);
    }

    private static DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate CreateGate(
        IDeveloperReceiptAuthenticator authenticator,
        bool requireAuthentication,
        MutableTimeProvider? timeProvider = null)
    {
        timeProvider ??= new MutableTimeProvider(NowUtc);
        var evaluator = new DeveloperReceiptAuthenticationCapabilityEvaluator(
            authenticator,
            new AgentOptions
            {
                RequireAuthenticatedDeveloperVerificationBeforeFinish = requireAuthentication
            },
            new DeveloperReceiptAuthenticationOptions
            {
                ExpirationWarningSeconds =
                    DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds
            },
            timeProvider);
        return new DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate(evaluator);
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class CountingAuthenticator(
        Func<DeveloperReceiptAuthenticationRuntimeStatus> readStatus)
        : IDeveloperReceiptAuthenticator
    {
        public int RuntimeStatusReads { get; private set; }
        public bool CanSign => true;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus()
        {
            RuntimeStatusReads++;
            return readStatus();
        }

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject) => throw new NotSupportedException();

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => false;
    }

    private sealed class ThrowingAuthenticator(string secret) : IDeveloperReceiptAuthenticator
    {
        public bool CanSign => false;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            throw new InvalidOperationException(secret);

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject) => throw new NotSupportedException();

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => false;
    }

    private sealed class CountingGate(WorkerExecutionAdmissionDecision decision)
        : IWorkerExecutionAdmissionGate
    {
        public int Checks { get; private set; }

        public Task<WorkerExecutionAdmissionDecision> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Checks++;
            return Task.FromResult(decision);
        }
    }
}

