using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;

namespace CodingAgent.UnitTests;

internal sealed class DeveloperReceiptAuthenticationTestFixture : IDisposable
{
    public static readonly DateTimeOffset NowUtc =
        new(2026, 8, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "coding-agent-developer-receipt-authentication-tests",
        Guid.NewGuid().ToString("N"));

    public DeveloperReceiptAuthenticationTestFixture() => Directory.CreateDirectory(root);

    public TestKey CreateKey(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = key.ExportPkcs8PrivateKeyPem();
        var subjectPublicKeyInfo = key.ExportSubjectPublicKeyInfo();
        var keyId = Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();
        var privateKeyPath = Path.Combine(root, $"{name}-{Guid.NewGuid():N}.pem");
        File.WriteAllText(privateKeyPath, privateKeyPem, new UTF8Encoding(false));
        return new TestKey(
            keyId,
            privateKeyPath,
            privateKeyPem,
            Convert.ToBase64String(subjectPublicKeyInfo));
    }

    public EcdsaDeveloperReceiptAuthenticator CreateAuthenticator(
        TestKey signingKey,
        long bundleSequence,
        params TrustedTestKey[] trustedKeys) =>
        CreateAuthenticator(signingKey, bundleSequence, minimumBundleSequence: 1, trustedKeys);

    public EcdsaDeveloperReceiptAuthenticator CreateAuthenticator(
        TestKey signingKey,
        long bundleSequence,
        long minimumBundleSequence,
        params TrustedTestKey[] trustedKeys)
    {
        var options = CreateOptions(
            signingKey,
            bundleSequence,
            minimumBundleSequence,
            trustedKeys);
        return EcdsaDeveloperReceiptAuthenticator.Load(options, new FixedTimeProvider(NowUtc));
    }

    public DeveloperReceiptAuthenticationOptions CreateOptions(
        TestKey signingKey,
        long bundleSequence,
        long minimumBundleSequence,
        params TrustedTestKey[] trustedKeys)
    {
        var bundleBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = EcdsaDeveloperReceiptAuthenticator.TrustBundleSchemaVersion,
            bundleSequence,
            validFromUtc = NowUtc.AddDays(-1),
            validUntilUtc = NowUtc.AddDays(30),
            keys = trustedKeys.Select(key => new
            {
                keyId = key.Key.KeyId,
                algorithm = EcdsaDeveloperReceiptAuthenticator.Algorithm,
                publicKeySubjectPublicKeyInfoBase64 = key.Key.PublicKeySubjectPublicKeyInfoBase64,
                revokedAtUtc = key.RevokedAtUtc
            }).ToArray()
        });
        var trustBundlePath = Path.Combine(root, $"trust-bundle-{Guid.NewGuid():N}.json");
        File.WriteAllBytes(trustBundlePath, bundleBytes);
        return new DeveloperReceiptAuthenticationOptions
        {
            Enabled = true,
            SigningKeyPath = signingKey.PrivateKeyPath,
            TrustBundlePath = trustBundlePath,
            TrustBundleSha256 = Convert.ToHexString(SHA256.HashData(bundleBytes)).ToLowerInvariant(),
            MinimumTrustBundleSequence = minimumBundleSequence
        };
    }

    public DeveloperReceiptAuthenticationOptions CreateAzureOptions(
        TestKey signingKey,
        long bundleSequence,
        long minimumBundleSequence,
        params TrustedTestKey[] trustedKeys)
    {
        var options = CreateOptions(
            signingKey,
            bundleSequence,
            minimumBundleSequence,
            trustedKeys);
        var tokenPath = Path.Combine(root, $"federated-token-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tokenPath, "test-token", new UTF8Encoding(false));
        options.Provider = DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider;
        options.SigningKeyPath = string.Empty;
        options.AzureKeyVaultKeyUri =
            "https://codingagentprod.vault.azure.net/keys/developer-receipt/0123456789abcdef0123456789abcdef";
        options.AzureSigningKeyId = signingKey.KeyId;
        options.AzureTenantId = "11111111-1111-1111-1111-111111111111";
        options.AzureClientId = "22222222-2222-2222-2222-222222222222";
        options.AzureFederatedTokenFilePath = tokenPath;
        options.AzureEgressProxyEndpoint =
            "http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128";
        return options;
    }
    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    internal sealed record TestKey(
        string KeyId,
        string PrivateKeyPath,
        string PrivateKeyPem,
        string PublicKeySubjectPublicKeyInfoBase64);

    internal sealed record TrustedTestKey(TestKey Key, DateTimeOffset? RevokedAtUtc = null);

    private sealed class FixedTimeProvider(DateTimeOffset nowUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => nowUtc;
    }
}
