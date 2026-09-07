using CodingAgent.Api.Configuration;
using CodingAgent.Application.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class SourceMutationLockOptionsValidatorTests
{
    [Theory]
    [InlineData("undefined-identity", "IdentityMode must be Path or Explicit")]
    [InlineData("sql-acquire", "SqlAcquireTimeoutSeconds must be between 1 and 300")]
    [InlineData("sql-cleanup", "SqlCleanupTimeoutSeconds must be between 1 and 120")]
    [InlineData("git-custody-timeout", "GitWorktreeCustodyAcquireTimeoutSeconds must be between 1 and 300")]
    [InlineData("production-identity", "Production API and Worker roles require SourceMutationLock:IdentityMode=Explicit")]
    [InlineData("signed-identity", "Signed source bindings require SourceMutationLock:IdentityMode=Explicit")]
    [InlineData("signature-header", "BindingSignatureHeaderName must be a valid HTTP header name")]
    [InlineData("hmac-key", "every key must be at least 32 UTF-8 bytes")]
    [InlineData("production-api-signing", "Production API requires SourceMutationLock:RequireSignedBindings=true")]
    [InlineData("production-worker-custody", "Production Worker requires SourceMutationLock:RequireGitWorktreeCustody=true")]
    public void Validate_RejectsEveryContractBranch(string scenario, string expectedFailure)
    {
        var options = CreateValidDevelopmentOptions();
        var runsApi = false;
        var runsWorker = false;
        var isProduction = false;

        switch (scenario)
        {
            case "undefined-identity":
                options.IdentityMode = (SourceMutationLockIdentityMode)int.MaxValue;
                break;
            case "sql-acquire":
                options.SqlAcquireTimeoutSeconds = 0;
                break;
            case "sql-cleanup":
                options.SqlCleanupTimeoutSeconds = 121;
                break;
            case "git-custody-timeout":
                options.GitWorktreeCustodyAcquireTimeoutSeconds = 301;
                break;
            case "production-identity":
                options.IdentityMode = SourceMutationLockIdentityMode.Path;
                isProduction = true;
                break;
            case "signed-identity":
                options.IdentityMode = SourceMutationLockIdentityMode.Path;
                options.RequireSignedBindings = true;
                break;
            case "signature-header":
                runsApi = true;
                options.RequireSignedBindings = true;
                options.BindingSignatureHeaderName = "Invalid Header";
                options.BindingSigningKeys = [new string('k', 32)];
                break;
            case "hmac-key":
                runsApi = true;
                options.RequireSignedBindings = true;
                options.BindingSigningKeys = ["too-short"];
                break;
            case "production-api-signing":
                runsApi = true;
                isProduction = true;
                break;
            case "production-worker-custody":
                runsWorker = true;
                isProduction = true;
                break;
            default:
                throw new InvalidOperationException($"Unknown validation scenario: {scenario}");
        }

        var validator = CreateValidator(runsApi, runsWorker, isProduction);
        var result = validator.Validate(Options.DefaultName, options);

        Assert.True(result.Failed);
        var failure = Assert.Single(result.Failures!);
        Assert.Contains(expectedFailure, failure, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_AcceptsCompleteProductionApiContract()
    {
        var validator = CreateValidator(runsApi: true, runsWorker: false, isProduction: true);

        var result = validator.Validate(Options.DefaultName, CreateValidProductionApiOptions());

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_AcceptsCompleteProductionWorkerContract()
    {
        var validator = CreateValidator(runsApi: false, runsWorker: true, isProduction: true);

        var result = validator.Validate(Options.DefaultName, CreateValidProductionWorkerOptions());

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_SkipsUnregisteredNamedOptions()
    {
        var validator = CreateValidator(runsApi: true, runsWorker: true, isProduction: true);
        var options = CreateValidDevelopmentOptions();
        options.IdentityMode = (SourceMutationLockIdentityMode)int.MaxValue;
        options.SqlCleanupTimeoutSeconds = 121;

        var result = validator.Validate("other", options);

        Assert.True(result.Skipped);
    }

    [Fact]
    public void ValidateConfiguration_MatchesOptionsPipelineFailureOrder()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["SourceMutationLock:IdentityMode"] = int.MaxValue.ToString(),
            ["SourceMutationLock:SqlAcquireTimeoutSeconds"] = "0",
            ["SourceMutationLock:SqlCleanupTimeoutSeconds"] = "121",
            ["SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds"] = "301",
            ["SourceMutationLock:RequireSignedBindings"] = "true",
            ["SourceMutationLock:BindingSignatureHeaderName"] = "Invalid Header",
            ["SourceMutationLock:BindingSigningKeys:0"] = "too-short",
            ["SourceMutationLock:RequireGitWorktreeCustody"] = "false"
        });
        var validator = new SourceMutationLockOptionsValidator(
            configuration,
            runsApi: true,
            runsWorker: true,
            isProduction: true);

        var preflightException = Assert.Throws<OptionsValidationException>(
            validator.ValidateConfiguration);

        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<SourceMutationLockOptions>>(validator);
        services.AddOptions<SourceMutationLockOptions>()
            .Bind(configuration.GetSection(SourceMutationLockOptions.SectionName));
        using var provider = services.BuildServiceProvider();
        var pipelineException = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<SourceMutationLockOptions>>().Value);

        Assert.Equal(pipelineException.OptionsName, preflightException.OptionsName);
        Assert.Equal(pipelineException.OptionsType, preflightException.OptionsType);
        Assert.Equal(pipelineException.Failures, preflightException.Failures);
        Assert.Equal(
            [
                "SourceMutationLock:IdentityMode must be Path or Explicit.",
                "SourceMutationLock:SqlAcquireTimeoutSeconds must be between 1 and 300.",
                "SourceMutationLock:SqlCleanupTimeoutSeconds must be between 1 and 120.",
                "SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds must be between 1 and 300.",
                "Production API and Worker roles require SourceMutationLock:IdentityMode=Explicit.",
                "Signed source bindings require SourceMutationLock:IdentityMode=Explicit.",
                "SourceMutationLock:BindingSignatureHeaderName must be a valid HTTP header name when signed bindings are enabled.",
                "Signed source bindings require one or more API-only HMAC keys, and every key must be at least 32 UTF-8 bytes.",
                "Production Worker requires SourceMutationLock:RequireGitWorktreeCustody=true."
            ],
            preflightException.Failures);
    }

    [Fact]
    public void ValidateConfiguration_DoesNotExposeBindingSigningKeyMaterial()
    {
        const string secret = "SENSITIVE-HMAC-KEY-MATERIAL";
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["SourceMutationLock:IdentityMode"] = "Explicit",
            ["SourceMutationLock:RequireSignedBindings"] = "true",
            ["SourceMutationLock:BindingSigningKeys:0"] = secret
        });
        var validator = new SourceMutationLockOptionsValidator(
            configuration,
            runsApi: true,
            runsWorker: false,
            isProduction: false);

        var exception = Assert.Throws<OptionsValidationException>(
            validator.ValidateConfiguration);

        Assert.Contains(
            "every key must be at least 32 UTF-8 bytes",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(secret, exception.ToString(), StringComparison.Ordinal);
    }

    private static SourceMutationLockOptionsValidator CreateValidator(
        bool runsApi,
        bool runsWorker,
        bool isProduction) => new(
            CreateConfiguration(new Dictionary<string, string?>()),
            runsApi,
            runsWorker,
            isProduction);

    private static IConfigurationRoot CreateConfiguration(
        IReadOnlyDictionary<string, string?> values) => new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    private static SourceMutationLockOptions CreateValidDevelopmentOptions() => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        SqlAcquireTimeoutSeconds = 30,
        SqlCleanupTimeoutSeconds = 15,
        GitWorktreeCustodyAcquireTimeoutSeconds = 10,
        RequireSignedBindings = false,
        RequireGitWorktreeCustody = false
    };

    private static SourceMutationLockOptions CreateValidProductionApiOptions() => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        SqlAcquireTimeoutSeconds = 30,
        SqlCleanupTimeoutSeconds = 15,
        GitWorktreeCustodyAcquireTimeoutSeconds = 10,
        RequireSignedBindings = true,
        BindingSignatureHeaderName = "X-Agent-Source-Binding-Signature",
        BindingSigningKeys = [new string('k', 32)],
        RequireGitWorktreeCustody = false
    };

    private static SourceMutationLockOptions CreateValidProductionWorkerOptions() => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        SqlAcquireTimeoutSeconds = 30,
        SqlCleanupTimeoutSeconds = 15,
        GitWorktreeCustodyAcquireTimeoutSeconds = 10,
        RequireSignedBindings = false,
        RequireGitWorktreeCustody = true
    };
}
