using CodingAgent.Application.Configuration;

namespace CodingAgent.UnitTests;

public sealed class DeveloperReceiptAuthenticationOptionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public void SignTimeoutOutsideProductionRange_IsIncomplete(int value)
    {
        var options = CreateCompleteOptions();
        options.SignTimeoutSeconds = value;

        Assert.True(options.HasAnySetting());
        Assert.False(options.HasCompleteSettings());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public void SignCancellationGraceOutsideProductionRange_IsIncomplete(int value)
    {
        var options = CreateCompleteOptions();
        options.SignCancellationGraceSeconds = value;

        Assert.True(options.HasAnySetting());
        Assert.False(options.HasCompleteSettings());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void MaxConcurrentSignOperationsOutsideProductionRange_IsIncomplete(int value)
    {
        var options = CreateCompleteOptions();
        options.MaxConcurrentSignOperations = value;

        Assert.True(options.HasAnySetting());
        Assert.False(options.HasCompleteSettings());
    }


    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void SignCapacityRecoveryStabilityOutsideProductionRange_IsIncomplete(int value)
    {
        var options = CreateCompleteOptions();
        options.SignCapacityRecoveryStabilitySeconds = value;

        Assert.True(options.HasAnySetting());
        Assert.False(options.HasCompleteSettings());
    }

    [Fact]
    public void DefaultDisabledOptions_DoNotActivatePartialConfiguration()
    {
        var options = new DeveloperReceiptAuthenticationOptions();

        Assert.False(options.HasAnySetting());
        Assert.False(options.HasCompleteSettings());
        Assert.Equal(10, options.SignTimeoutSeconds);
        Assert.Equal(2, options.SignCancellationGraceSeconds);
        Assert.Equal(2, options.MaxConcurrentSignOperations);
        Assert.Equal(30, options.SignCapacityRecoveryStabilitySeconds);
    }

    [Fact]
    public void CompleteConfiguration_AcceptsBoundaryValues()
    {
        var minimum = CreateCompleteOptions();
        minimum.SignTimeoutSeconds = DeveloperReceiptAuthenticationOptions.MinimumSignTimeoutSeconds;
        minimum.SignCancellationGraceSeconds =
            DeveloperReceiptAuthenticationOptions.MinimumSignCancellationGraceSeconds;
        minimum.MaxConcurrentSignOperations =
            DeveloperReceiptAuthenticationOptions.MinimumMaxConcurrentSignOperations;
        minimum.SignCapacityRecoveryStabilitySeconds =
            DeveloperReceiptAuthenticationOptions.MinimumSignCapacityRecoveryStabilitySeconds;
        var maximum = CreateCompleteOptions();
        maximum.SignTimeoutSeconds = DeveloperReceiptAuthenticationOptions.MaximumSignTimeoutSeconds;
        maximum.SignCancellationGraceSeconds =
            DeveloperReceiptAuthenticationOptions.MaximumSignCancellationGraceSeconds;
        maximum.MaxConcurrentSignOperations =
            DeveloperReceiptAuthenticationOptions.MaximumMaxConcurrentSignOperations;
        maximum.SignCapacityRecoveryStabilitySeconds =
            DeveloperReceiptAuthenticationOptions.MaximumSignCapacityRecoveryStabilitySeconds;

        Assert.True(minimum.HasCompleteSettings());
        Assert.True(maximum.HasCompleteSettings());
    }

    [Fact]
    public void AzureKeyVaultConfiguration_RequiresMutuallyExclusiveCanonicalFields()
    {
        var options = CreateCompleteAzureOptions();

        Assert.True(options.HasCompleteSettings());

        options.SigningKeyPath = "local.pem";
        Assert.False(options.HasCompleteSettings());
    }

    [Theory]
    [InlineData("https://vault.vault.azure.net/keys/key")]
    [InlineData("https://vault.vault.azure.net/keys/key/latest")]
    [InlineData("http://vault.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://vault.example.com/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://vault.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef?x=1")]
    [InlineData("https://ab.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://abcdefghijklmnopqrstuvwxy.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://prod.west.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://prod--vault.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://-prod.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    [InlineData("https://prod-.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef")]
    public void AzureKeyVaultConfiguration_RejectsNonCanonicalVersionedKeyUri(string keyUri)
    {
        var options = CreateCompleteAzureOptions();
        options.AzureKeyVaultKeyUri = keyUri;

        Assert.False(options.HasCompleteSettings());
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("abcdefghijklmnopqrstuvwx")]
    public void AzureKeyVaultConfiguration_AcceptsCanonicalVaultNameBoundaries(string vaultName)
    {
        var options = CreateCompleteAzureOptions();
        options.AzureKeyVaultKeyUri =
            $"https://{vaultName}.vault.azure.net/keys/key/0123456789abcdef0123456789abcdef";

        Assert.True(options.HasCompleteSettings());
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://proxy.example:3128")]
    [InlineData("http://proxy.example")]
    [InlineData("http://user:secret@proxy.example:3128")]
    [InlineData("http://proxy.example:3128/path")]
    [InlineData("http://PROXY.example:3128")]
    [InlineData("http://127.0.0.1:3128")]
    public void AzureKeyVaultConfiguration_RejectsNonCanonicalEgressProxy(string proxyEndpoint)
    {
        var options = CreateCompleteAzureOptions();
        options.AzureEgressProxyEndpoint = proxyEndpoint;

        Assert.False(options.HasCompleteSettings());
    }

    [Fact]
    public void UnsupportedProvider_IsIncompleteAndActivatesValidation()
    {
        var options = CreateCompleteOptions();
        options.Provider = "default-credential";

        Assert.True(options.HasAnySetting());
        Assert.False(options.HasCompleteSettings());
    }

    [Fact]
    public void LocalPemProvider_RejectsAzureOnlyTuning()
    {
        var options = CreateCompleteOptions();
        options.AzureMaxRetries++;

        Assert.False(options.HasCompleteSettings());
    }

    private static DeveloperReceiptAuthenticationOptions CreateCompleteAzureOptions()
    {
        var tokenPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "federated-token.txt"));
        return new DeveloperReceiptAuthenticationOptions
        {
            Enabled = true,
            Provider = DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider,
            TrustBundlePath = "trust-bundle.json",
            TrustBundleSha256 = new string('a', 64),
            MinimumTrustBundleSequence = 1,
            ExpirationWarningSeconds =
                DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds,
            AzureKeyVaultKeyUri =
                "https://codingagentprod.vault.azure.net/keys/developer-receipt/0123456789abcdef0123456789abcdef",
            AzureSigningKeyId = new string('b', 64),
            AzureTenantId = "11111111-1111-1111-1111-111111111111",
            AzureClientId = "22222222-2222-2222-2222-222222222222",
            AzureFederatedTokenFilePath = tokenPath,
            AzureEgressProxyEndpoint =
                "http://coding-agent-egress-proxy.coding-agent-egress.svc.cluster.local:3128"
        };
    }
    private static DeveloperReceiptAuthenticationOptions CreateCompleteOptions() => new()
    {
        Enabled = true,
        SigningKeyPath = "signing-key.pem",
        TrustBundlePath = "trust-bundle.json",
        TrustBundleSha256 = new string('a', 64),
        MinimumTrustBundleSequence = 1,
        ExpirationWarningSeconds =
            DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds
    };
}
