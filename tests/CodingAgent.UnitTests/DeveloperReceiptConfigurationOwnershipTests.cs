using System.Globalization;
using System.Security.Cryptography;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptConfigurationOwnershipTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("pre-register")]
    [InlineData("replace")]
    [InlineData("mutate")]
    [InlineData("configuration")]
    public async Task LazySigner_UsesValidatedMaterialRatherThanLaterBindingOptions(string mutation)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var original = fixture.CreateKey("admitted");
        var replacement = fixture.CreateKey("replacement");
        var options = fixture.CreateOptions(original, 1, 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(original));
        var other = fixture.CreateOptions(replacement, 2, 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(replacement));
        var configuration = Configuration(options);
        var services = Services();
        if (mutation == "pre-register") services.AddSingleton(other);
        services.AddCodingAgent(configuration);
        if (mutation == "replace") services.Replace(ServiceDescriptor.Singleton(other));
        if (mutation == "configuration")
            foreach (var entry in Values(other)) configuration[entry.Key] = entry.Value;
        using var provider = services.BuildServiceProvider();
        if (mutation == "mutate") CopyProperties(other, provider.GetRequiredService<DeveloperReceiptAuthenticationOptions>());

        var authenticator = provider.GetRequiredService<IDeveloperReceiptAuthenticator>();
        Assert.IsType<BoundedDeveloperReceiptAuthenticator>(authenticator);
        var subject = new byte[] { 1, 2, 3 };
        var receipt = await authenticator.SignAsync("snapshot-test/v1", subject, CancellationToken.None);
        Assert.Equal(original.KeyId, receipt.KeyId);
        Assert.Equal(1, receipt.TrustBundleSequence);
        using var verifier = EcdsaDeveloperReceiptAuthenticator.Load(options, new FixedTimeProvider());
        Assert.True(verifier.Verify("snapshot-test/v1", receipt, subject));
        Assert.Equal(new byte[] { 1, 2, 3 }, subject);
    }

    [Theory]
    [InlineData("Enabled")]
    [InlineData("Provider")]
    [InlineData("MinimumTrustBundleSequence")]
    [InlineData("SignTimeoutSeconds")]
    [InlineData("SignCancellationGraceSeconds")]
    [InlineData("MaxConcurrentSignOperations")]
    [InlineData("SignCapacityRecoveryStabilitySeconds")]
    public async Task LazySigner_RetainsAdmittedEnablementProviderTrustAndBounds(string property)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("bounds");
        var options = fixture.CreateOptions(key, 1, 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var services = Services();
        services.AddCodingAgent(Configuration(options));
        using var provider = services.BuildServiceProvider();
        var exposed = provider.GetRequiredService<DeveloperReceiptAuthenticationOptions>();
        var member = typeof(DeveloperReceiptAuthenticationOptions).GetProperty(property)!;
        object value = property switch
        {
            "Enabled" => false,
            "Provider" => "unsupported",
            "MinimumTrustBundleSequence" => 2L,
            _ => 0
        };
        member.SetValue(exposed, value);

        var authenticator = provider.GetRequiredService<IDeveloperReceiptAuthenticator>();
        Assert.IsType<BoundedDeveloperReceiptAuthenticator>(authenticator);
        var receipt = await authenticator.SignAsync("snapshot-test/v1", new byte[] { 4 }, CancellationToken.None);
        Assert.Equal(key.KeyId, receipt.KeyId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisabledRegistration_CannotBeEnabledThroughRawOptions(bool preRegistered)
    {
        var services = Services();
        if (preRegistered) services.AddSingleton(new DeveloperReceiptAuthenticationOptions { Enabled = true });
        services.AddCodingAgent(Configuration(new DeveloperReceiptAuthenticationOptions()), runsWorker: false);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<DeveloperReceiptAuthenticationOptions>().Enabled = true;
        Assert.Same(DisabledDeveloperReceiptAuthenticator.Instance,
            provider.GetRequiredService<IDeveloperReceiptAuthenticator>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DirectBoundaryValidator_CapturesEnablementAtConstruction(bool enabled, bool mutate)
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = enabled };
        var validator = new DeveloperReceiptAuthenticationBoundaryStartupValidator(
            options, DisabledDeveloperReceiptAuthenticator.Instance);
        if (mutate) options.Enabled = !enabled;
        if (enabled)
            await Assert.ThrowsAsync<InvalidOperationException>(() => validator.StartAsync(CancellationToken.None));
        else
            await validator.StartAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DirectPossessionValidator_CapturesEnablementAtConstruction(bool enabled, bool mutate)
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = enabled };
        var authenticator = new CountingAuthenticator();
        var validator = new DeveloperReceiptAuthenticationPossessionStartupValidator(
            options, authenticator, NullLogger<DeveloperReceiptAuthenticationPossessionStartupValidator>.Instance);
        if (mutate) options.Enabled = !enabled;
        if (enabled)
            await Assert.ThrowsAsync<InvalidOperationException>(() => validator.StartAsync(CancellationToken.None));
        else
            await validator.StartAsync(CancellationToken.None);
        Assert.Equal(enabled ? 1 : 0, authenticator.SignCalls);
    }

    [Theory]
    [InlineData("before-services")]
    [InlineData("after-services")]
    public async Task RegisteredStartupValidators_UseAdmittedEnablement(string mutation)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("hosted");
        var options = fixture.CreateOptions(key, 1, 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var services = Services();
        services.AddCodingAgent(Configuration(options));
        services.Replace(ServiceDescriptor.Singleton<IDeveloperReceiptAuthenticator>(DisabledDeveloperReceiptAuthenticator.Instance));
        using var provider = services.BuildServiceProvider();
        var exposed = provider.GetRequiredService<DeveloperReceiptAuthenticationOptions>();
        if (mutation == "before-services") exposed.Enabled = false;
        var hosted = provider.GetServices<IHostedService>().ToArray();
        if (mutation == "after-services") exposed.Enabled = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            hosted.OfType<DeveloperReceiptAuthenticationBoundaryStartupValidator>().Single().StartAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            hosted.OfType<DeveloperReceiptAuthenticationPossessionStartupValidator>().Single().StartAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("enabled")]
    [InlineData("provider")]
    [InlineData("interval")]
    public async Task Recovery_CapturesPolicyBeforeBackgroundExecutionAndStillProvesPossession(string mutation)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("recovery");
        var options = fixture.CreateAzureOptions(key, 1, 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var admittedUri = options.AzureKeyVaultKeyUri;
        var attempts = 0;
        var signer = new DelegateDigestSigner((digest, _) =>
        {
            Interlocked.Increment(ref attempts);
            using var signingKey = ECDsa.Create();
            signingKey.ImportFromPem(key.PrivateKeyPem);
            return ValueTask.FromResult(new AzureKeyVaultSignResult(admittedUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                signingKey.SignHash(digest.Span, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
        });
        var verifier = EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(options, key.KeyId, new FixedTimeProvider());
        var azure = new AzureKeyVaultDeveloperReceiptAuthenticator(verifier, signer, admittedUri, key.KeyId);
        using var boundary = new BoundedDeveloperReceiptAuthenticator(azure, options, new FixedTimeProvider(),
            NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var intervals = new List<TimeSpan>();
        Task Delay(TimeSpan interval, CancellationToken cancellationToken)
        {
            intervals.Add(interval);
            if (intervals.Count == 1) return Task.CompletedTask;
            observed.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        using var service = new DeveloperReceiptAuthenticationProviderRecoveryService(options, boundary,
            NullLogger<DeveloperReceiptAuthenticationProviderRecoveryService>.Instance, Delay);
        if (mutation == "enabled") options.Enabled = false;
        if (mutation == "provider") options.Provider = DeveloperReceiptAuthenticationOptions.LocalPemProvider;
        if (mutation == "interval") options.ProviderProbeIntervalSeconds = 3600;
        await service.StartAsync(CancellationToken.None);
        try
        {
            await Task.WhenAny(observed.Task, service.ExecuteTask!).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(observed.Task.IsCompletedSuccessfully, "Admitted recovery loop was silently suppressed.");
            Assert.Equal(1, Volatile.Read(ref attempts));
            Assert.Equal(2, intervals.Count);
            Assert.All(intervals, interval => Assert.Equal(TimeSpan.FromSeconds(30), interval));
            Assert.False(boundary.RequiresProviderRecoveryProbe);
            Assert.Equal(DeveloperReceiptAuthenticationRuntimeCondition.Ready, boundary.GetRuntimeStatus().Condition);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IneligibleRecovery_DoesNotBecomeEnabledAfterConstruction(bool initiallyEnabled)
    {
        var options = new DeveloperReceiptAuthenticationOptions { Enabled = initiallyEnabled };
        using var boundary = new BoundedDeveloperReceiptAuthenticator(new CountingAuthenticator(), options,
            new FixedTimeProvider(), NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);
        var delays = 0;
        Task Delay(TimeSpan interval, CancellationToken token)
        {
            Interlocked.Increment(ref delays);
            throw new InvalidOperationException("Ineligible provider must not schedule probes.");
        }
        using var service = new DeveloperReceiptAuthenticationProviderRecoveryService(options, boundary,
            NullLogger<DeveloperReceiptAuthenticationProviderRecoveryService>.Instance, Delay);
        options.Enabled = true;
        options.Provider = DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider;
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref delays));
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider());
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        return services;
    }

    private static IConfigurationRoot Configuration(DeveloperReceiptAuthenticationOptions options) =>
        new ConfigurationBuilder().AddValidAgentSecurityDefaults().AddInMemoryCollection(Values(options)).Build();

    private static Dictionary<string, string?> Values(DeveloperReceiptAuthenticationOptions options) =>
        typeof(DeveloperReceiptAuthenticationOptions).GetProperties().Where(p => p.CanWrite).ToDictionary(
            p => $"{DeveloperReceiptAuthenticationOptions.SectionName}:{p.Name}",
            p => Convert.ToString(p.GetValue(options), CultureInfo.InvariantCulture), StringComparer.Ordinal);

    private static void CopyProperties(DeveloperReceiptAuthenticationOptions source, DeveloperReceiptAuthenticationOptions target)
    {
        foreach (var property in typeof(DeveloperReceiptAuthenticationOptions).GetProperties().Where(p => p.CanWrite))
            property.SetValue(target, property.GetValue(source));
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DeveloperReceiptAuthenticationTestFixture.NowUtc;
    }

    private sealed class CountingAuthenticator : IDeveloperReceiptAuthenticator
    {
        public int SignCalls { get; private set; }
        public bool CanSign => true;
        public DeveloperReceiptAuthenticationRuntimeStatus GetRuntimeStatus() =>
            new(DeveloperReceiptAuthenticationRuntimeCondition.Ready);
        public DeveloperReceiptAuthentication Sign(string domain, ReadOnlySpan<byte> subject)
        {
            SignCalls++;
            return new("test", "test", "test", 1, "test");
        }
        public bool Verify(string domain, DeveloperReceiptAuthentication authentication, ReadOnlySpan<byte> subject) => false;
    }

    private sealed class DelegateDigestSigner(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<AzureKeyVaultSignResult>> sign) : IAzureKeyVaultDigestSigner
    {
        public ValueTask<AzureKeyVaultSignResult> SignDigestAsync(ReadOnlyMemory<byte> digest, CancellationToken token) => sign(digest, token);
    }
}
