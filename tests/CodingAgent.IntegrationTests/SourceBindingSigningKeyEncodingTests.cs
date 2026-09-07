using System.Text;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Security;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace CodingAgent.IntegrationTests;

public sealed class SourceBindingSigningKeyEncodingTests
{
    private const string ProjectPath = "/workspace/repositories/repo-440";
    private const string SourceIdentity = "tenant-a/storage-7/repository-440";
    private const string Header = "X-Agent-Source-Binding-Signature";
    private const string StartupFailure = "Signed source bindings require one or more API-only HMAC keys, and every key must be at least 32 UTF-8 bytes.";
    private const string HealthFailure = "every configured source-binding HMAC key must be at least 32 UTF-8 bytes";
    private const string EncodingFailure = "Source binding signing keys must contain well-formed Unicode text.";
    private static readonly string OtherKey = new('r', 32);

    // IDs, not raw keys or malformed text, are used in theory/TRX names.
    public static IEnumerable<object[]> MalformedRings() => Rings(12);
    public static IEnumerable<object[]> ValidRings() => Rings(8);
    public static IEnumerable<object[]> MalformedIds() => Enumerable.Range(0, 12).Select(id => new object[] { id });
    public static IEnumerable<object[]> ValidIds() => Enumerable.Range(0, 8).Select(id => new object[] { id });
    public static IEnumerable<object[]> MalformedPayloads()
    {
        for (var id = 0; id < 12; id++)
            for (var field = 0; field < 2; field++)
                yield return new object[] { id, field };
    }

    private static IEnumerable<object[]> Rings(int count)
    {
        for (var id = 0; id < count; id++)
            for (var ring = 0; ring < 3; ring++)
                yield return new object[] { id, ring };
    }

    [Theory]
    [MemberData(nameof(MalformedRings))]
    public void OptionsGuard_RejectsMalformedKeyInEveryRingPosition(int id, int ring)
    {
        var options = OptionsFor(Ring(MalformedKey(id), ring));
        Assert.False(options.HasStrongBindingSigningKeys());
    }

    [Theory]
    [MemberData(nameof(MalformedRings))]
    public void StartupPreflight_RejectsMalformedKeyWithoutDisclosure(int id, int ring)
    {
        var options = OptionsFor(Ring(MalformedKey(id), ring));
        var validator = Validator(ConfigurationFor(options));
        AssertStartupFailure(Assert.Throws<OptionsValidationException>(validator.ValidateConfiguration));
    }

    [Theory]
    [MemberData(nameof(MalformedRings))]
    public void OptionsPipeline_RejectsMalformedKeyWithoutDisclosure(int id, int ring)
    {
        using var provider = Provider(ConfigurationFor(OptionsFor(Ring(MalformedKey(id), ring))));
        AssertStartupFailure(Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<SourceMutationLockOptions>>().Value));
    }

    [Theory]
    [MemberData(nameof(MalformedRings))]
    public void Verifier_RejectsKeyBeforeReplacementAliasCanAuthenticate(int id, int ring)
    {
        var malformed = MalformedKey(id);
        var replacement = Replacement(malformed);
        Assert.NotEqual(malformed, replacement);
        var context = SignedRequest(replacement);
        SourceIdentityBindingVerifier? verifier = null;
        var exception = Record.Exception(() => verifier = new SourceIdentityBindingVerifier(OptionsFor(Ring(malformed, ring))));
        if (exception is null)
        {
            var accepted = verifier!.TryValidate(context.Request, ProjectPath, SourceIdentity, out _);
            Assert.Fail($"malformed signing key was materialized; replacement_key_signature_accepted={accepted}");
        }
        AssertEncodingFailure(exception);
    }

    [Theory]
    [MemberData(nameof(MalformedIds))]
    public void SigningHelper_RejectsKeyBeforeProducingReplacementAlias(int id)
    {
        var malformed = MalformedKey(id);
        string? signature = null;
        var exception = Record.Exception(() => signature = SourceIdentityBindingVerifier.CreateSignature(malformed, ProjectPath, SourceIdentity));
        if (exception is null)
        {
            var alias = signature == SourceIdentityBindingVerifier.CreateSignature(Replacement(malformed), ProjectPath, SourceIdentity);
            Assert.Fail($"malformed signing key produced a signature; replacement_key_signature_equal={alias}");
        }
        AssertEncodingFailure(exception);
    }

    [Theory]
    [MemberData(nameof(MalformedIds))]
    public async Task ConfigurationHealth_RejectsMalformedSigningKey(int id)
    {
        var result = await Health(OptionsFor([MalformedKey(id)]));
        var reportsKeyFailure = result.Description?.Contains(HealthFailure, StringComparison.Ordinal) == true;
        Assert.True(result.Status == HealthStatus.Unhealthy && reportsKeyFailure,
            $"malformed signing key health status={result.Status}; hmac_failure_present={reportsKeyFailure}");
        Assert.DoesNotContain(MalformedKey(id), result.Description!, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ValidRings))]
    public async Task ValidKeyRing_PreservesStartupPipelineHealthAndRotatedSignatures(int id, int ring)
    {
        var key = ValidKey(id);
        var keys = Ring(key, ring);
        var options = OptionsFor(keys);
        Assert.True(options.HasStrongBindingSigningKeys());
        Assert.Equal(keys, options.GetConfiguredBindingSigningKeys());
        var configuration = ConfigurationFor(options);
        Validator(configuration).ValidateConfiguration();
        using var provider = Provider(configuration);
        var bound = provider.GetRequiredService<IOptions<SourceMutationLockOptions>>().Value;
        Assert.Equal(keys, bound.GetConfiguredBindingSigningKeys());
        var verifier = new SourceIdentityBindingVerifier(bound);
        foreach (var candidate in keys)
        {
            Assert.True(verifier.TryValidate(SignedRequest(candidate).Request, ProjectPath, SourceIdentity, out var error));
            Assert.Null(error);
        }
        Assert.Equal(HealthStatus.Healthy, (await Health(bound)).Status);
    }

    [Theory]
    [MemberData(nameof(ValidIds))]
    public void ValidKey_SignatureGoldenVectorsRemainUnchanged(int id)
    {
        string[] signatures =
        [
            "v1=c2aa1c2ee4454b71da73f59d66b782c16852bf6978db8395e70e52b560258bcc",
            "v1=ca9a44e3377fc110ba3a1fb5a29f0a9f210d2caf73f214f8102181aef1672b72",
            "v1=c043d4a87cbdac145778a6ddcf04521b22fb5870463be7c1dd943c8d0118fbe9",
            "v1=117ccd342e3b672b2728ccf83f79ee86dfdf960ce1be8dce0f18d1da2cdd9e4f",
            "v1=2e5137a00c96334125b602dff959be550290bac307db355de66d025e777a6b69",
            "v1=2510d897e724545c4886d8d26330da9effc9a3bfa32b1205aeaff10d2c2e83b0",
            "v1=2a6a2b9e4272f78bc4fbf2ec158bd446ac30bc16decf7ed4dbad60e1ac84fcfb",
            "v1=c4d68fa5dbc62645be7481f07cf8e32b334ecd01b05666458728e8a1fd2cef4e"
        ];
        Assert.Equal(signatures[id], SourceIdentityBindingVerifier.CreateSignature(ValidKey(id), ProjectPath, SourceIdentity));
    }

    [Theory]
    [MemberData(nameof(ValidIds))]
    public void ExistingShortKeyAndEmptyKeyRestrictionsRemain(int id)
    {
        var key = id switch
        {
            0 => "",
            1 => " \t ",
            2 => new string('a', 31),
            3 => new string('a', 28) + "\u00E9",
            4 => new string('a', 28) + "e\u0301",
            5 => new string('a', 27) + "\U0001F600",
            6 => new string('a', 21) + "\u4E2D\u6587\U0010FFFF",
            7 => new string('\uFFFD', 10),
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
        var options = OptionsFor([key]);
        Assert.False(options.HasStrongBindingSigningKeys());
        var result = Validator(ConfigurationFor(options)).Validate(Options.DefaultName, options);
        Assert.True(result.Failed);
        Assert.Equal(StartupFailure, Assert.Single(result.Failures!));
    }

    [Theory]
    [MemberData(nameof(ValidIds))]
    public void ValidSignature_CannotBeReboundOrAuthenticatedWithAnotherKey(int id)
    {
        var verifier = new SourceIdentityBindingVerifier(OptionsFor([ValidKey(id)]));
        var request = SignedRequest(ValidKey(id)).Request;
        Assert.False(verifier.TryValidate(request, ProjectPath + "-other", SourceIdentity, out _));
        Assert.False(verifier.TryValidate(request, ProjectPath, SourceIdentity + "-other", out _));
        Assert.False(verifier.TryValidate(SignedRequest(OtherKey).Request, ProjectPath, SourceIdentity, out _));
    }

    [Theory]
    [MemberData(nameof(MalformedPayloads))]
    public void ExistingPayloadNormalizationStillRejectsMalformedText(int id, int field)
    {
        var key = ValidKey(0);
        var verifier = new SourceIdentityBindingVerifier(OptionsFor([key]));
        Assert.False(verifier.TryValidate(SignedRequest(key).Request,
            field == 0 ? MalformedKey(id) : ProjectPath,
            field == 1 ? MalformedKey(id) : SourceIdentity, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void UnsignedDevelopmentStillAllowsNoKeyAndNoSignature()
    {
        var verifier = new SourceIdentityBindingVerifier(new SourceMutationLockOptions());
        Assert.True(verifier.TryValidate(new DefaultHttpContext().Request, ProjectPath, null, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void EnabledEmptyRingStillCannotAuthenticate()
    {
        var verifier = new SourceIdentityBindingVerifier(OptionsFor([]));
        Assert.False(verifier.TryValidate(SignedRequest(ValidKey(0)).Request, ProjectPath, SourceIdentity, out var error));
        Assert.Contains("signature is invalid", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingSignatureHexCaseAndSingleHeaderContractRemain()
    {
        var key = ValidKey(0);
        var verifier = new SourceIdentityBindingVerifier(OptionsFor([key]));
        var signature = SourceIdentityBindingVerifier.CreateSignature(key, ProjectPath, SourceIdentity);
        var context = new DefaultHttpContext();
        context.Request.Headers[Header] = "v1=" + signature[3..].ToUpperInvariant();
        Assert.True(verifier.TryValidate(context.Request, ProjectPath, SourceIdentity, out _));
        context.Request.Headers[Header] = new StringValues(new[] { signature, signature });
        Assert.False(verifier.TryValidate(context.Request, ProjectPath, SourceIdentity, out var error));
        Assert.Equal($"Exactly one {Header} header is required.", error);
    }

    [Fact]
    public void BindingPayloadNormalizationRemainsSeparateFromKeyBytes()
    {
        var key = ValidKey(0);
        var context = new DefaultHttpContext();
        context.Request.Headers[Header] = SourceIdentityBindingVerifier.CreateSignature(key,
            ProjectPath + "/e\u0301", "  " + SourceIdentity + "/e\u0301  ");
        var verifier = new SourceIdentityBindingVerifier(OptionsFor([key]));
        Assert.True(verifier.TryValidate(context.Request, ProjectPath + "/\u00E9", SourceIdentity + "/\u00E9", out _));
    }

    [Fact]
    public void ConfiguredKeyTrimmingDeduplicationAndBlankFilteringRemain()
    {
        var key = ValidKey(0);
        var options = OptionsFor(["  " + key + "  ", "", "\t", null!, key, OtherKey]);
        Assert.Equal(new[] { key, OtherKey }, options.GetConfiguredBindingSigningKeys());
        Assert.True(options.HasStrongBindingSigningKeys());
        var verifier = new SourceIdentityBindingVerifier(options);
        Assert.True(verifier.TryValidate(SignedRequest(key).Request, ProjectPath, SourceIdentity, out _));
    }

    [Fact]
    public void DistinctUnicodeKeySpellingsAreNotNormalizedOrDeduplicated()
    {
        var composed = new string('a', 30) + "\u00E9";
        var decomposed = new string('a', 30) + "e\u0301";
        var options = OptionsFor([composed, decomposed]);
        Assert.Equal(new[] { composed, decomposed }, options.GetConfiguredBindingSigningKeys());
        Assert.NotEqual(SourceIdentityBindingVerifier.CreateSignature(composed, ProjectPath, SourceIdentity),
            SourceIdentityBindingVerifier.CreateSignature(decomposed, ProjectPath, SourceIdentity));
        var verifier = new SourceIdentityBindingVerifier(options);
        Assert.True(verifier.TryValidate(SignedRequest(composed).Request, ProjectPath, SourceIdentity, out _));
        Assert.True(verifier.TryValidate(SignedRequest(decomposed).Request, ProjectPath, SourceIdentity, out _));
    }

    private static void AssertStartupFailure(OptionsValidationException exception)
    {
        Assert.Equal(Options.DefaultName, exception.OptionsName);
        Assert.Equal(typeof(SourceMutationLockOptions), exception.OptionsType);
        Assert.Equal(StartupFailure, Assert.Single(exception.Failures));
        Assert.Equal(StartupFailure, exception.Message);
    }

    private static void AssertEncodingFailure(Exception? exception)
    {
        var argument = Assert.IsType<ArgumentException>(exception);
        Assert.Equal("signingKey", argument.ParamName);
        Assert.Equal(EncodingFailure + " (Parameter 'signingKey')", argument.Message);
        Assert.Null(argument.InnerException);
    }

    private static string[] Ring(string key, int ring) => ring switch
    {
        0 => [key],
        1 => [key, OtherKey],
        2 => [OtherKey, key],
        _ => throw new ArgumentOutOfRangeException(nameof(ring))
    };

    private static SourceMutationLockOptions OptionsFor(string[] keys) => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        RequireSignedBindings = true,
        BindingSignatureHeaderName = Header,
        BindingSigningKeys = [.. keys]
    };

    private static IConfigurationRoot ConfigurationFor(SourceMutationLockOptions options)
    {
        var values = new Dictionary<string, string?>
        {
            ["SourceMutationLock:IdentityMode"] = "Explicit",
            ["SourceMutationLock:RequireSignedBindings"] = "true",
            ["SourceMutationLock:BindingSignatureHeaderName"] = Header
        };
        for (var i = 0; i < options.BindingSigningKeys.Count; i++)
            values[$"SourceMutationLock:BindingSigningKeys:{i}"] = options.BindingSigningKeys[i];
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static SourceMutationLockOptionsValidator Validator(IConfiguration configuration) =>
        new(configuration, runsApi: true, runsWorker: false, isProduction: true);

    private static ServiceProvider Provider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<SourceMutationLockOptions>>(Validator(configuration));
        services.AddOptions<SourceMutationLockOptions>().Bind(configuration.GetSection(SourceMutationLockOptions.SectionName));
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext SignedRequest(string key)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[Header] = SourceIdentityBindingVerifier.CreateSignature(key, ProjectPath, SourceIdentity);
        return context;
    }

    private static string Replacement(string value) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value));

    private static string MalformedKey(int id)
    {
        var half = new string('s', 16);
        return id switch
        {
            0 => "\uD800" + half + half,
            1 => "\uDC00" + half + half,
            2 => half + "\uD800" + half,
            3 => half + "\uDC00" + half,
            4 => half + half + "\uD800",
            5 => half + half + "\uDC00",
            6 => half + "\uDC00\uD800" + half,
            7 => half + "\uD800\uD800" + half,
            8 => half + "\uDC00\uDC00" + half,
            9 => half + "\uD800a\uDC00" + half,
            10 => half + "\uD800\uD83D\uDE00" + half,
            11 => half + "\uD83D\uDE00\uDC00" + half,
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
    }

    private static string ValidKey(int id) => id switch
    {
        0 => new string('a', 32),
        1 => new string('a', 29) + "\uFFFD",
        2 => new string('a', 30) + "\u00E9",
        3 => new string('a', 29) + "e\u0301",
        4 => new string('a', 28) + "\U0001F600",
        5 => new string('a', 22) + "\u4E2D\u6587\U0010FFFF",
        6 => new string('a', 4092) + "\U0001F600",
        7 => "interior whitespace key " + new string('v', 32),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    // Configuration-only health: the API role does not probe SQL, the network,
    // native TLS, Docker, or an external control plane in these tests.
    private static Task<HealthCheckResult> Health(SourceMutationLockOptions sourceOptions)
    {
        var api = new AgentApiOptions
        {
            RequireApiKey = true,
            RequireHumanApproval = true,
            Credentials = [new AgentApiCredentialOptions
            {
                ApiKey = new string('a', 32), CredentialIdSha256 = new string('b', 64),
                TenantIdSha256 = new string('c', 64), PrincipalIdSha256 = new string('d', 64),
                Scopes = AgentApiOptions.AllScopes.ToList()
            }]
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "agent.example.com",
            ["AgentJobs:Provider"] = "SqlServer",
            ["AgentConversations:Provider"] = "SqlServer",
            ["AgentJournal:Provider"] = "SqlServer",
            ["Agent:MaxInputTokensPerRun"] = "32000000",
            ["Agent:MaxOutputTokensPerRun"] = "1048576",
            ["Agent:MaxTotalTokensPerRun"] = "33048576",
            ["OpenAI:MaxInputTokensPerCall"] = "1000000",
            ["OpenAI:MaxOutputTokensPerCall"] = "32768"
        }).Build();
        var check = new AgentConfigurationHealthCheck(new AgentHostOptions { Role = AgentHostRole.Api }, api,
            new AgentSecurityOptions(), new AgentExecutionOptions(), sourceOptions,
            new OpenAIOptions { Endpoint = "https://api.openai.example/v1" }, configuration, new TestEnvironment());
        return check.CheckHealthAsync(new HealthCheckContext());
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "CodingAgent.IntegrationTests";
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
