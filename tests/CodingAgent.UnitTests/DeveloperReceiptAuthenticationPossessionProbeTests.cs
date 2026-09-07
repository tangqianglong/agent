using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptAuthenticationPossessionProbeTests
{
    [Fact]
    public async Task StartupValidator_TransientProviderOutageKeepsHostRunningAndAdmissionDrained()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("startup-transient");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var signer = new DelegateDigestSigner((_, _) =>
            ValueTask.FromException<AzureKeyVaultSignResult>(
                new DeveloperReceiptAuthenticationProviderUnavailableException()));
        using var boundary = CreateBoundary(options, signer);
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            options,
            boundary,
            NullLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>.Instance);

        await validator.StartAsync(CancellationToken.None);

        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            boundary.GetRuntimeStatus().Condition);
        Assert.True(boundary.RequiresProviderRecoveryProbe);
    }

    [Fact]
    public async Task StartupValidator_PermanentProviderFailureStopsStartupWithoutLeakingConfiguration()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("startup-permanent");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var signer = new DelegateDigestSigner((_, _) =>
            ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                RandomNumberGenerator.GetBytes(AzureKeyVaultRestDigestSigner.SignatureBytes))));
        using var boundary = CreateBoundary(options, signer);
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            options,
            boundary,
            NullLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            validator.StartAsync(CancellationToken.None));

        Assert.Equal(
            "Developer receipt authentication startup possession validation failed.",
            exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(options.AzureKeyVaultKeyUri, exception.ToString(), StringComparison.Ordinal);
        Assert.False(boundary.RequiresProviderRecoveryProbe);
    }

    [Fact]
    public async Task RecoveryService_TransientFailureThenSuccessRestoresReadiness()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("recovery-transient");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var attempts = 0;
        var signer = new DelegateDigestSigner((digest, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new DeveloperReceiptAuthenticationProviderUnavailableException();
            }

            return ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                SignDigest(key.PrivateKeyPem, digest.Span)));
        });
        using var boundary = CreateBoundary(options, signer);
        var thirdDelayEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var delayCalls = 0;
        Task Delay(TimeSpan _, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref delayCalls) <= 2)
                return Task.CompletedTask;
            thirdDelayEntered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var service = new DeveloperReceiptAuthenticationProviderRecoveryService(
            options,
            boundary,
            NullLogger<DeveloperReceiptAuthenticationProviderRecoveryService>.Instance,
            Delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await thirdDelayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, Volatile.Read(ref attempts));
            Assert.False(boundary.RequiresProviderRecoveryProbe);
            Assert.Equal(
                DeveloperReceiptAuthenticationRuntimeCondition.Ready,
                boundary.GetRuntimeStatus().Condition);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    [Fact]
    public async Task RecoveryService_PermanentFailureDisablesFurtherPossessionProbes()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("recovery-permanent");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var attempts = 0;
        var signer = new DelegateDigestSigner((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            return ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                RandomNumberGenerator.GetBytes(AzureKeyVaultRestDigestSigner.SignatureBytes)));
        });
        using var boundary = CreateBoundary(options, signer);
        var secondDelayEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var delayCalls = 0;
        Task Delay(TimeSpan _, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref delayCalls) == 1)
                return Task.CompletedTask;
            secondDelayEntered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var service = new DeveloperReceiptAuthenticationProviderRecoveryService(
            options,
            boundary,
            NullLogger<DeveloperReceiptAuthenticationProviderRecoveryService>.Instance,
            Delay);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await secondDelayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, Volatile.Read(ref attempts));
            Assert.False(boundary.RequiresProviderRecoveryProbe);
            Assert.Equal(
                DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
                boundary.GetRuntimeStatus().Condition);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    [Fact]
    public void AddCodingAgent_AzureProviderUsesBoundedBoundaryAndRegistersAllValidators()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("di-azure");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var values = CreateConfigurationValues(options);
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(values)
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddCodingAgent(configuration, runsWorker: true, isProduction: false);
        using var provider = services.BuildServiceProvider();

        var authenticator = provider.GetRequiredService<IDeveloperReceiptAuthenticator>();
        var hostedServices = provider.GetServices<IHostedService>().ToArray();

        Assert.IsType<BoundedDeveloperReceiptAuthenticator>(authenticator);
        Assert.Single(hostedServices.OfType<DeveloperReceiptAuthenticationBoundaryStartupValidator>());
        Assert.Single(hostedServices.OfType<DeveloperReceiptAuthenticationPossessionStartupValidator>());
        Assert.Single(hostedServices.OfType<DeveloperReceiptAuthenticationProviderRecoveryService>());
    }

    private static BoundedDeveloperReceiptAuthenticator CreateBoundary(
        DeveloperReceiptAuthenticationOptions options,
        IAzureKeyVaultDigestSigner signer)
    {
        var verifier = EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(
            options,
            options.AzureSigningKeyId,
            new FixedTimeProvider(DeveloperReceiptAuthenticationTestFixture.NowUtc));
        var authenticator = new AzureKeyVaultDeveloperReceiptAuthenticator(
            verifier,
            signer,
            options.AzureKeyVaultKeyUri,
            options.AzureSigningKeyId);
        return new BoundedDeveloperReceiptAuthenticator(
            authenticator,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(1),
            maximumConcurrency: 1,
            TimeSpan.FromSeconds(1),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);
    }

    private static Dictionary<string, string?> CreateConfigurationValues(
        DeveloperReceiptAuthenticationOptions options) =>
        new(StringComparer.Ordinal)
        {
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:Enabled"] = "true",
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:Provider"] = options.Provider,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:TrustBundlePath"] = options.TrustBundlePath,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:TrustBundleSha256"] = options.TrustBundleSha256,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:MinimumTrustBundleSequence"] =
                options.MinimumTrustBundleSequence.ToString(CultureInfo.InvariantCulture),
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:AzureKeyVaultKeyUri"] = options.AzureKeyVaultKeyUri,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:AzureSigningKeyId"] = options.AzureSigningKeyId,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:AzureTenantId"] = options.AzureTenantId,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:AzureClientId"] = options.AzureClientId,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:AzureFederatedTokenFilePath"] =
                options.AzureFederatedTokenFilePath,
            [$"{DeveloperReceiptAuthenticationOptions.SectionName}:AzureEgressProxyEndpoint"] =
                options.AzureEgressProxyEndpoint
        };

    private static byte[] SignDigest(string privateKeyPem, ReadOnlySpan<byte> digest)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        return key.SignHash(
            digest,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private sealed class DelegateDigestSigner(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<AzureKeyVaultSignResult>> sign) :
        IAzureKeyVaultDigestSigner
    {
        public ValueTask<AzureKeyVaultSignResult> SignDigestAsync(
            ReadOnlyMemory<byte> digest,
            CancellationToken cancellationToken) => sign(digest, cancellationToken);
    }

    private sealed class FixedTimeProvider(DateTimeOffset nowUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => nowUtc;
    }
}
