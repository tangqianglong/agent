using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

[Collection(ProviderMetricsCollection.Name)]
public sealed class AzureKeyVaultDeveloperReceiptAuthenticatorTests
{
    [Fact]
    public async Task SignAsync_HashesCanonicalInputAndLocallyVerifiesBeforePublishing()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("azure-valid");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 7,
            minimumBundleSequence: 7,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        byte[]? observedDigest = null;
        var signer = new DelegateDigestSigner((digest, _) =>
        {
            observedDigest = digest.ToArray();
            return ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                SignDigest(key.PrivateKeyPem, digest.Span)));
        });
        using var authenticator = CreateAuthenticator(options, signer);
        var subject = Encoding.UTF8.GetBytes("durable-receipt-subject");

        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            authenticator.GetRuntimeStatus().Condition);
        Assert.True(authenticator.RequiresRecoveryProbe);

        var authentication = await authenticator.SignAsync(
            "developer-command/v3",
            subject,
            CancellationToken.None);

        var unsigned = new DeveloperReceiptAuthentication(
            EcdsaDeveloperReceiptAuthenticator.AuthenticationContractId,
            EcdsaDeveloperReceiptAuthenticator.Algorithm,
            key.KeyId,
            7,
            string.Empty);
        var canonicalInput = EcdsaDeveloperReceiptAuthenticator.CreateSignatureInput(
            "developer-command/v3",
            unsigned,
            subject);
        try
        {
            Assert.Equal(SHA256.HashData(canonicalInput), observedDigest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(canonicalInput);
            if (observedDigest is not null)
                CryptographicOperations.ZeroMemory(observedDigest);
        }
        Assert.True(authenticator.Verify("developer-command/v3", authentication, subject));
        Assert.Equal(key.KeyId, authentication.KeyId);
        Assert.Equal(7, authentication.TrustBundleSequence);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            authenticator.GetRuntimeStatus().Condition);
        Assert.False(authenticator.RequiresRecoveryProbe);
    }

    [Fact]
    public async Task SignAsync_InvalidProviderSignatureFailsClosedAndStopsInfiniteRecovery()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("azure-invalid-signature");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var signer = new DelegateDigestSigner((_, _) =>
            ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                RandomNumberGenerator.GetBytes(64))));
        using var authenticator = CreateAuthenticator(options, signer);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authenticator.SignAsync(
                "developer-command/v3",
                Encoding.UTF8.GetBytes("subject"),
                CancellationToken.None).AsTask());

        Assert.Contains("local trust-bundle verification", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(options.AzureKeyVaultKeyUri, exception.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            authenticator.GetRuntimeStatus().Condition);
        Assert.False(authenticator.RequiresRecoveryProbe);
    }

    [Fact]
    public async Task SignAsync_TransientFailureDrainsAdmissionAndLaterSuccessRecovers()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("azure-transient");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var attempts = 0;
        var signer = new DelegateDigestSigner((digest, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new DeveloperReceiptAuthenticationProviderUnavailableException();
            return ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                SignDigest(key.PrivateKeyPem, digest.Span)));
        });
        using var authenticator = CreateAuthenticator(options, signer);
        var subject = Encoding.UTF8.GetBytes("subject");

        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
            authenticator.SignAsync(
                "developer-command/v3",
                subject,
                CancellationToken.None).AsTask());
        Assert.True(authenticator.RequiresRecoveryProbe);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            authenticator.GetRuntimeStatus().Condition);

        var authentication = await authenticator.SignAsync(
            "developer-command/v3",
            subject,
            CancellationToken.None);

        Assert.True(authenticator.Verify("developer-command/v3", authentication, subject));
        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Ready,
            authenticator.GetRuntimeStatus().Condition);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SignAsync_WrongProviderMetadataFailsClosed(
        bool wrongKeyId,
        bool wrongAlgorithm)
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("azure-metadata");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var signer = new DelegateDigestSigner((digest, _) =>
            ValueTask.FromResult(new AzureKeyVaultSignResult(
                wrongKeyId
                    ? "https://codingagentprod.vault.azure.net/keys/developer-receipt/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                    : options.AzureKeyVaultKeyUri,
                wrongAlgorithm ? "RS256" : AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                SignDigest(key.PrivateKeyPem, digest.Span))));
        using var authenticator = CreateAuthenticator(options, signer);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authenticator.SignAsync(
                "developer-command/v3",
                Encoding.UTF8.GetBytes("subject"),
                CancellationToken.None).AsTask());

        Assert.False(authenticator.RequiresRecoveryProbe);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            authenticator.GetRuntimeStatus().Condition);
    }

    [Fact]
    public async Task SignAsync_CallerCancellationPropagatesAndRequiresBoundedRecoveryProbe()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("azure-cancel");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var providerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var signer = new DelegateDigestSigner(async (_, cancellationToken) =>
        {
            providerEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        });
        using var authenticator = CreateAuthenticator(options, signer);
        using var cancellation = new CancellationTokenSource();

        var operation = authenticator.SignAsync(
            "developer-command/v3",
            Encoding.UTF8.GetBytes("subject"),
            cancellation.Token).AsTask();
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        Assert.True(authenticator.RequiresRecoveryProbe);
        Assert.Equal(
            DeveloperReceiptAuthenticationRuntimeCondition.Unavailable,
            authenticator.GetRuntimeStatus().Condition);
    }

    [Fact]
    public async Task AvailabilityTransitions_UseOnlyBoundedStateTagValues()
    {
        using var fixture = new DeveloperReceiptAuthenticationTestFixture();
        var key = fixture.CreateKey("azure-availability-metric");
        var options = fixture.CreateAzureOptions(
            key,
            bundleSequence: 1,
            minimumBundleSequence: 1,
            new DeveloperReceiptAuthenticationTestFixture.TrustedTestKey(key));
        var attempts = 0;
        var signer = new DelegateDigestSigner((digest, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 2)
                throw new DeveloperReceiptAuthenticationProviderUnavailableException();
            return ValueTask.FromResult(new AzureKeyVaultSignResult(
                options.AzureKeyVaultKeyUri,
                AzureKeyVaultRestDigestSigner.SignatureAlgorithm,
                SignDigest(key.PrivateKeyPem, digest.Span)));
        });
        var measurements = new ConcurrentQueue<KeyValuePair<string, object?>[]>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (string.Equals(
                    instrument.Name,
                    "coding_agent.developer_receipt_signing.provider_availability_transitions",
                    StringComparison.Ordinal))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            measurements.Enqueue(tags.ToArray()));
        listener.Start();
        using var authenticator = CreateAuthenticator(options, signer);
        var subject = Encoding.UTF8.GetBytes("subject");

        await authenticator.SignAsync(
            "developer-command/v3",
            subject,
            CancellationToken.None);
        await Assert.ThrowsAsync<DeveloperReceiptAuthenticationProviderUnavailableException>(() =>
            authenticator.SignAsync(
                "developer-command/v3",
                subject,
                CancellationToken.None).AsTask());

        Assert.Equal(2, measurements.Count);
        Assert.Equal(
            ["available", "unavailable"],
            measurements.Select(tags =>
            {
                var tag = Assert.Single(tags);
                Assert.Equal("state", tag.Key);
                return Assert.IsType<string>(tag.Value);
            }).ToArray());
    }

    private static AzureKeyVaultDeveloperReceiptAuthenticator CreateAuthenticator(
        CodingAgent.Application.Configuration.DeveloperReceiptAuthenticationOptions options,
        IAzureKeyVaultDigestSigner signer)
    {
        var verifier = EcdsaDeveloperReceiptAuthenticator.LoadVerificationOnly(
            options,
            options.AzureSigningKeyId,
            new FixedTimeProvider(DeveloperReceiptAuthenticationTestFixture.NowUtc));
        return new AzureKeyVaultDeveloperReceiptAuthenticator(
            verifier,
            signer,
            options.AzureKeyVaultKeyUri,
            options.AzureSigningKeyId);
    }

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
