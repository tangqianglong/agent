using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Health;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperReceiptAuthenticationHealthCheckTests
{
    private static readonly DateTimeOffset NowUtc =
        new(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ActiveCapability_BecomesDegradedBeforeExpiryAndUnhealthyAtExpiry()
    {
        var timeProvider = new MutableTimeProvider(NowUtc);
        using var harness = AuthenticationHarness.Create(
            timeProvider,
            validUntilUtc: NowUtc.AddDays(30));
        var healthCheck = CreateRequiredHealthCheck(harness, timeProvider);

        var healthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = NowUtc.AddDays(23);
        var degraded = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = NowUtc.AddDays(30);
        var unhealthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal(1L, healthy.Data["trustBundleSequence"]);
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.Contains("expired", unhealthy.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScheduledSigningKeyRevocation_DrainsThenFailsClosed()
    {
        var timeProvider = new MutableTimeProvider(NowUtc);
        using var harness = AuthenticationHarness.Create(
            timeProvider,
            validUntilUtc: NowUtc.AddDays(30),
            signingKeyRevokedAtUtc: NowUtc.AddDays(10));
        var healthCheck = CreateRequiredHealthCheck(harness, timeProvider);

        var healthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = NowUtc.AddDays(3);
        var degraded = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        timeProvider.UtcNow = NowUtc.AddDays(10);
        var unhealthy = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.Contains("inactive", unhealthy.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RequiredAuthentication_DisabledOrDisposedCapabilityIsUnhealthy()
    {
        var timeProvider = new MutableTimeProvider(NowUtc);
        var options = CreateOptions();
        var disabled = CreateHealthCheck(
            DisabledDeveloperReceiptAuthenticator.Instance,
            CreateRequiredAgentOptions(),
            options,
            timeProvider);
        var disabledResult = await disabled.CheckHealthAsync(new HealthCheckContext());

        using var harness = AuthenticationHarness.Create(
            timeProvider,
            validUntilUtc: NowUtc.AddDays(30));
        harness.Authenticator.Dispose();
        var disposed = CreateRequiredHealthCheck(harness, timeProvider);
        var disposedResult = await disposed.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, disabledResult.Status);
        Assert.Equal(HealthStatus.Unhealthy, disposedResult.Status);
        Assert.Contains("unavailable", disabledResult.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unavailable", disposedResult.Description, StringComparison.OrdinalIgnoreCase);
    }


    [Theory]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacitySaturated,
        "retained")]
    [InlineData(
        DeveloperReceiptAuthenticationRuntimeCondition.SigningCapacityRecovering,
        "stability")]
    public async Task RetainedCapacityState_DrainsReadinessWithBoundedDescription(
        DeveloperReceiptAuthenticationRuntimeCondition condition,
        string expectedDescriptionFragment)
    {
        var healthCheck = CreateHealthCheck(
            new StaticStatusAuthenticator(new DeveloperReceiptAuthenticationRuntimeStatus(
                condition,
                TrustBundleSequence: 7,
                TrustBundleValidUntilUtc: NowUtc.AddDays(30))),
            CreateRequiredAgentOptions(),
            CreateOptions(),
            new MutableTimeProvider(NowUtc));

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(expectedDescriptionFragment, result.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(7L, result.Data["trustBundleSequence"]);
    }

    [Fact]
    public async Task AuthenticationNotRequired_DoesNotMakeDevelopmentWorkerUnready()
    {
        var healthCheck = CreateHealthCheck(
            DisabledDeveloperReceiptAuthenticator.Instance,
            new AgentOptions
            {
                RequireAuthenticatedDeveloperVerificationBeforeFinish = false
            },
            CreateOptions(),
            new MutableTimeProvider(NowUtc));

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("not required", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FailureDescription_DoesNotExposeKeyPathIdDigestPemOrExceptionDetail()
    {
        const string secret =
            "/opt/private/signing-key.pem|aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|PRIVATE KEY";
        var healthCheck = CreateHealthCheck(
            new ThrowingAuthenticator(secret),
            CreateRequiredAgentOptions(),
            CreateOptions(),
            new MutableTimeProvider(NowUtc));

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());
        var rendered = $"{result.Description}|{string.Join('|', result.Data.Values)}";

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.DoesNotContain(secret, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("signing-key.pem", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', 64), rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreCanceledProbe_PropagatesCancellationWithoutInspectingMaterial()
    {
        var authenticator = new CountingAuthenticator();
        var healthCheck = CreateHealthCheck(
            authenticator,
            CreateRequiredAgentOptions(),
            CreateOptions(),
            new MutableTimeProvider(NowUtc));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            healthCheck.CheckHealthAsync(new HealthCheckContext(), cancellation.Token));

        Assert.Equal(0, authenticator.RuntimeStatusReads);
    }

    private static DeveloperReceiptAuthenticationHealthCheck CreateRequiredHealthCheck(
        AuthenticationHarness harness,
        TimeProvider timeProvider) =>
        CreateHealthCheck(
            harness.Authenticator,
            CreateRequiredAgentOptions(),
            harness.Options,
            timeProvider);

    private static DeveloperReceiptAuthenticationHealthCheck CreateHealthCheck(
        IDeveloperReceiptAuthenticator authenticator,
        AgentOptions agentOptions,
        DeveloperReceiptAuthenticationOptions authenticationOptions,
        TimeProvider timeProvider) =>
        new(new DeveloperReceiptAuthenticationCapabilityEvaluator(
            authenticator,
            agentOptions,
            authenticationOptions,
            timeProvider));

    private static AgentOptions CreateRequiredAgentOptions() => new()
    {
        RequireFreshDeveloperVerificationBeforeFinish = true,
        RequireAuthenticatedDeveloperVerificationBeforeFinish = true
    };

    private static DeveloperReceiptAuthenticationOptions CreateOptions() => new()
    {
        ExpirationWarningSeconds =
            DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds
    };

    private sealed class AuthenticationHarness : IDisposable
    {
        private readonly string directory;

        private AuthenticationHarness(
            string directory,
            EcdsaDeveloperReceiptAuthenticator authenticator,
            DeveloperReceiptAuthenticationOptions options)
        {
            this.directory = directory;
            Authenticator = authenticator;
            Options = options;
        }

        public EcdsaDeveloperReceiptAuthenticator Authenticator { get; }
        public DeveloperReceiptAuthenticationOptions Options { get; }

        public static AuthenticationHarness Create(
            TimeProvider timeProvider,
            DateTimeOffset validUntilUtc,
            DateTimeOffset? signingKeyRevokedAtUtc = null)
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "coding-agent-developer-receipt-health-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var subjectPublicKeyInfo = key.ExportSubjectPublicKeyInfo();
            var keyId = Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();
            var signingKeyPath = Path.Combine(directory, "signing-key.pem");
            var trustBundlePath = Path.Combine(directory, "trust-bundle.json");
            File.WriteAllText(
                signingKeyPath,
                key.ExportPkcs8PrivateKeyPem(),
                new UTF8Encoding(false));
            var trustBundle = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = EcdsaDeveloperReceiptAuthenticator.TrustBundleSchemaVersion,
                bundleSequence = 1,
                validFromUtc = NowUtc.AddDays(-1),
                validUntilUtc,
                keys = new[]
                {
                    new
                    {
                        keyId,
                        algorithm = EcdsaDeveloperReceiptAuthenticator.Algorithm,
                        publicKeySubjectPublicKeyInfoBase64 = Convert.ToBase64String(subjectPublicKeyInfo),
                        revokedAtUtc = signingKeyRevokedAtUtc
                    }
                }
            });
            File.WriteAllBytes(trustBundlePath, trustBundle);
            var options = new DeveloperReceiptAuthenticationOptions
            {
                Enabled = true,
                SigningKeyPath = signingKeyPath,
                TrustBundlePath = trustBundlePath,
                TrustBundleSha256 = Convert.ToHexString(SHA256.HashData(trustBundle)).ToLowerInvariant(),
                MinimumTrustBundleSequence = 1,
                ExpirationWarningSeconds =
                    DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds
            };
            return new AuthenticationHarness(
                directory,
                EcdsaDeveloperReceiptAuthenticator.Load(options, timeProvider),
                options);
        }

        public void Dispose()
        {
            Authenticator.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class StaticStatusAuthenticator(
        DeveloperReceiptAuthenticationRuntimeStatus status) : IDeveloperReceiptAuthenticator
    {
        public bool CanSign => status.CanSign;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() => status;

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

    private sealed class CountingAuthenticator : IDeveloperReceiptAuthenticator
    {
        public int RuntimeStatusReads { get; private set; }
        public bool CanSign => true;

        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus()
        {
            RuntimeStatusReads++;
            return new(
                DeveloperReceiptAuthenticationRuntimeCondition.Ready,
                1,
                NowUtc.AddDays(30));
        }

        public DeveloperReceiptAuthentication Sign(
            string receiptDomain,
            ReadOnlySpan<byte> receiptSubject) => throw new NotSupportedException();

        public bool Verify(
            string receiptDomain,
            DeveloperReceiptAuthentication authentication,
            ReadOnlySpan<byte> receiptSubject) => false;
    }
}
