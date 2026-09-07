using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;

namespace CodingAgent.IntegrationTests;

/// <summary>
/// Provides process-lifetime, real P-256 signing and digest-pinned trust material for Production
/// Worker hosts. The files remain stable for every WebApplicationFactory created by this test run.
/// </summary>
internal static class TestDeveloperReceiptAuthenticationMaterial
{
    private static readonly Lazy<Material> Current = new(Create, LazyThreadSafetyMode.ExecutionAndPublication);

    public static void Configure(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var material = Current.Value;
        builder.UseSetting("Agent:RequireFreshDeveloperVerificationBeforeFinish", "true");
        builder.UseSetting("Agent:RequireAuthenticatedDeveloperVerificationBeforeFinish", "true");
        builder.UseSetting("DeveloperReceiptAuthentication:Enabled", "true");
        builder.UseSetting(
            "DeveloperReceiptAuthentication:SigningKeyPath",
            material.SigningKeyPath);
        builder.UseSetting(
            "DeveloperReceiptAuthentication:TrustBundlePath",
            material.TrustBundlePath);
        builder.UseSetting(
            "DeveloperReceiptAuthentication:TrustBundleSha256",
            material.TrustBundleSha256);
        builder.UseSetting("DeveloperReceiptAuthentication:MinimumTrustBundleSequence", "1");
        builder.UseSetting(
            "DeveloperReceiptAuthentication:ExpirationWarningSeconds",
            DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
    }

    private static Material Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subjectPublicKeyInfo = key.ExportSubjectPublicKeyInfo();
        var keyId = Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)).ToLowerInvariant();
        var nowUtc = DateTimeOffset.UtcNow;
        var trustBundleBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = EcdsaDeveloperReceiptAuthenticator.TrustBundleSchemaVersion,
            bundleSequence = 1,
            validFromUtc = nowUtc.AddDays(-1),
            validUntilUtc = nowUtc.AddDays(30),
            keys = new[]
            {
                new
                {
                    keyId,
                    algorithm = EcdsaDeveloperReceiptAuthenticator.Algorithm,
                    publicKeySubjectPublicKeyInfoBase64 = Convert.ToBase64String(subjectPublicKeyInfo),
                    revokedAtUtc = (DateTimeOffset?)null
                }
            }
        });

        var directory = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "integration-developer-receipt-authentication",
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var signingKeyPath = Path.Combine(directory, "signing-key.pem");
        var trustBundlePath = Path.Combine(directory, "trust-bundle.json");
        File.WriteAllText(signingKeyPath, key.ExportPkcs8PrivateKeyPem(), new UTF8Encoding(false));
        File.WriteAllBytes(trustBundlePath, trustBundleBytes);

        return new Material(
            signingKeyPath,
            trustBundlePath,
            Convert.ToHexString(SHA256.HashData(trustBundleBytes)).ToLowerInvariant());
    }

    private sealed record Material(
        string SigningKeyPath,
        string TrustBundlePath,
        string TrustBundleSha256);
}
