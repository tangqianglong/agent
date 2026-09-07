using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodingAgent.UnitTests;

public sealed class OpenAIOptionsValidationTests
{
    public static TheoryData<string, int> ValuesOutsideProductionRanges => new()
    {
        { nameof(OpenAIOptions.JsonRetryCount), OpenAIOptions.MinimumJsonRetryCount - 1 },
        { nameof(OpenAIOptions.JsonRetryCount), OpenAIOptions.MaximumJsonRetryCount + 1 },
        { nameof(OpenAIOptions.RequestTimeoutSeconds), int.MinValue },
        { nameof(OpenAIOptions.RequestTimeoutSeconds), OpenAIOptions.MinimumRequestTimeoutSeconds - 1 },
        { nameof(OpenAIOptions.RequestTimeoutSeconds), OpenAIOptions.MaximumRequestTimeoutSeconds + 1 },
        { nameof(OpenAIOptions.RequestTimeoutSeconds), int.MaxValue },
        { nameof(OpenAIOptions.RetryBaseDelayMilliseconds), int.MinValue },
        { nameof(OpenAIOptions.RetryBaseDelayMilliseconds), OpenAIOptions.MinimumRetryBaseDelayMilliseconds - 1 },
        { nameof(OpenAIOptions.RetryBaseDelayMilliseconds), OpenAIOptions.MaximumRetryBaseDelayMilliseconds + 1 },
        { nameof(OpenAIOptions.RetryBaseDelayMilliseconds), int.MaxValue },
        { nameof(OpenAIOptions.RetryMaxDelaySeconds), int.MinValue },
        { nameof(OpenAIOptions.RetryMaxDelaySeconds), OpenAIOptions.MinimumRetryMaxDelaySeconds - 1 },
        { nameof(OpenAIOptions.RetryMaxDelaySeconds), OpenAIOptions.MaximumRetryMaxDelaySeconds + 1 },
        { nameof(OpenAIOptions.RetryMaxDelaySeconds), int.MaxValue },
        { nameof(OpenAIOptions.ModelCatalogCacheSeconds), int.MinValue },
        { nameof(OpenAIOptions.ModelCatalogCacheSeconds), OpenAIOptions.MinimumModelCatalogCacheSeconds - 1 },
        { nameof(OpenAIOptions.ModelCatalogCacheSeconds), OpenAIOptions.MaximumModelCatalogCacheSeconds + 1 },
        { nameof(OpenAIOptions.ModelCatalogCacheSeconds), int.MaxValue },
        { nameof(OpenAIOptions.MaxCachedModelClients), int.MinValue },
        { nameof(OpenAIOptions.MaxCachedModelClients), OpenAIOptions.MinimumCachedModelClients - 1 },
        { nameof(OpenAIOptions.MaxCachedModelClients), OpenAIOptions.MaximumCachedModelClients + 1 },
        { nameof(OpenAIOptions.MaxCachedModelClients), int.MaxValue },
        { nameof(OpenAIOptions.MaxInputTokensPerCall), int.MinValue },
        { nameof(OpenAIOptions.MaxInputTokensPerCall), OpenAIOptions.MinimumInputTokensPerCall - 1 },
        { nameof(OpenAIOptions.MaxInputTokensPerCall), OpenAIOptions.MaximumInputTokensPerCall + 1 },
        { nameof(OpenAIOptions.MaxInputTokensPerCall), int.MaxValue },
        { nameof(OpenAIOptions.MaxOutputTokensPerCall), int.MinValue },
        { nameof(OpenAIOptions.MaxOutputTokensPerCall), OpenAIOptions.MinimumOutputTokensPerCall - 1 },
        { nameof(OpenAIOptions.MaxOutputTokensPerCall), OpenAIOptions.MaximumOutputTokensPerCall + 1 },
        { nameof(OpenAIOptions.MaxOutputTokensPerCall), int.MaxValue }
    };

    [Fact]
    public void ValidateProductionRanges_AcceptsDefaults()
    {
        var options = new OpenAIOptions();

        options.ValidateProductionRanges();

        Assert.Equal(1_000_000, options.MaxInputTokensPerCall);
        Assert.Equal(32_768, options.MaxOutputTokensPerCall);
    }

    [Fact]
    public void ValidateProductionRanges_AcceptsInclusiveBoundaries()
    {
        var minimums = new OpenAIOptions
        {
            JsonRetryCount = OpenAIOptions.MinimumJsonRetryCount,
            RequestTimeoutSeconds = OpenAIOptions.MinimumRequestTimeoutSeconds,
            RetryBaseDelayMilliseconds = OpenAIOptions.MinimumRetryBaseDelayMilliseconds,
            RetryMaxDelaySeconds = OpenAIOptions.MinimumRetryMaxDelaySeconds,
            ModelCatalogCacheSeconds = OpenAIOptions.MinimumModelCatalogCacheSeconds,
            MaxCachedModelClients = OpenAIOptions.MinimumCachedModelClients,
            MaxInputTokensPerCall = OpenAIOptions.MinimumInputTokensPerCall,
            MaxOutputTokensPerCall = OpenAIOptions.MinimumOutputTokensPerCall
        };
        var maximums = new OpenAIOptions
        {
            JsonRetryCount = OpenAIOptions.MaximumJsonRetryCount,
            RequestTimeoutSeconds = OpenAIOptions.MaximumRequestTimeoutSeconds,
            RetryBaseDelayMilliseconds = OpenAIOptions.MaximumRetryBaseDelayMilliseconds,
            RetryMaxDelaySeconds = OpenAIOptions.MaximumRetryMaxDelaySeconds,
            ModelCatalogCacheSeconds = OpenAIOptions.MaximumModelCatalogCacheSeconds,
            MaxCachedModelClients = OpenAIOptions.MaximumCachedModelClients,
            MaxInputTokensPerCall = OpenAIOptions.MaximumInputTokensPerCall,
            MaxOutputTokensPerCall = OpenAIOptions.MaximumOutputTokensPerCall
        };

        minimums.ValidateProductionRanges();
        maximums.ValidateProductionRanges();
    }

    [Theory]
    [MemberData(nameof(ValuesOutsideProductionRanges))]
    public void ValidateProductionRanges_RejectsUnsafeInteger(string propertyName, int value)
    {
        var options = WithIntegerOption(propertyName, value);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Equal(propertyName, exception.ParamName);
        Assert.Contains($"OpenAI:{propertyName}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateProductionRanges_RejectsRetryMaximumShorterThanBaseDelay()
    {
        var options = new OpenAIOptions
        {
            RetryBaseDelayMilliseconds = 1_001,
            RetryMaxDelaySeconds = 1
        };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(options.ValidateProductionRanges);

        Assert.Equal(nameof(OpenAIOptions.RetryMaxDelaySeconds), exception.ParamName);
        Assert.Contains(nameof(OpenAIOptions.RetryBaseDelayMilliseconds), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MaximumProductionRanges_AreAcceptedByTimerAndCacheArithmetic()
    {
        var options = new OpenAIOptions
        {
            JsonRetryCount = OpenAIOptions.MaximumJsonRetryCount,
            RequestTimeoutSeconds = OpenAIOptions.MaximumRequestTimeoutSeconds,
            RetryBaseDelayMilliseconds = OpenAIOptions.MaximumRetryBaseDelayMilliseconds,
            RetryMaxDelaySeconds = OpenAIOptions.MaximumRetryMaxDelaySeconds,
            ModelCatalogCacheSeconds = OpenAIOptions.MaximumModelCatalogCacheSeconds
        };
        options.ValidateProductionRanges();

        var requestTimeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
        using var cancellation = new CancellationTokenSource();
        cancellation.CancelAfter(requestTimeout);
        var delay = Task.Delay(requestTimeout, cancellation.Token);
        cancellation.Cancel();

        var maximumRetryDelayMilliseconds = checked((long)options.RetryMaxDelaySeconds * 1000);
        var maximumRetryJitterMilliseconds = maximumRetryDelayMilliseconds / 4;
        _ = TimeSpan.FromMilliseconds(checked(maximumRetryDelayMilliseconds + maximumRetryJitterMilliseconds));
        _ = DateTimeOffset.UtcNow.AddSeconds(options.ModelCatalogCacheSeconds);
        Assert.True(delay.IsCanceled);
    }

    [Fact]
    public void AddCodingAgent_RejectsUnsafeOpenAIIntegerBeforeRegisteringServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.RequestTimeoutSeconds)}"] = int.MaxValue.ToString()
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Equal(nameof(OpenAIOptions.RequestTimeoutSeconds), exception.ParamName);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_RejectsRequiredEgressProxyWithoutEndpointBeforeRegisteringServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.RequireEgressProxy)}"] = bool.TrueString
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("OpenAI:EgressProxyEndpoint", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("HTTP_PROXY", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Theory]
    [InlineData("http://user:must-not-appear@proxy.example:3128", "credentials")]
    [InlineData("http://proxy.example:3128/connect/must-not-appear", "path")]
    [InlineData("http://proxy.example:3128?token=must-not-appear", "query string")]
    [InlineData("http://proxy.example:3128#must-not-appear", "fragment")]
    [InlineData("socks5://proxy.example:1080/must-not-appear", "HTTP or HTTPS")]
    public void AddCodingAgent_RejectsUnsafeEgressProxyBeforeRegisteringServices(
        string configuredProxy,
        string expectedReason)
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.EgressProxyEndpoint)}"] = configuredProxy,
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.RequireEgressProxy)}"] = bool.TrueString
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: true));

        Assert.Contains("OpenAI:EgressProxyEndpoint", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedReason, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-appear", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Theory]
    [InlineData("https://provider.example/v1?api_key=must-not-appear", "query string")]
    [InlineData("https://user:must-not-appear@provider.example/v1", "user information")]
    [InlineData("https://@provider.example/v1", "user information")]
    public void AddCodingAgent_RejectsSecretBearingOpenAIEndpointBeforeRegisteringServices(
        string configuredEndpoint,
        string expectedReason)
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.Endpoint)}"] = configuredEndpoint
            })
            .Build();
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Contains(expectedReason, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-appear", exception.Message, StringComparison.Ordinal);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_RegistersOneFrozenEndpointIdentityForAllProviderComponents()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.Endpoint)}"] =
                    "HTTPS://PROVIDER-A.Example:443/v1/TenantA/",
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.ApiKey)}"] = "test-key"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<OpenAICompatibilityHandler>>(
            NullLogger<OpenAICompatibilityHandler>.Instance);
        services.AddSingleton<ILogger<AgentChatCompletionProvider>>(
            NullLogger<AgentChatCompletionProvider>.Instance);
        services.AddSingleton<ILogger<OpenAIModelCatalogService>>(
            NullLogger<OpenAIModelCatalogService>.Instance);
        services.AddCodingAgent(configuration, runsWorker: false);
        using var provider = services.BuildServiceProvider();

        var endpoint = provider.GetRequiredService<OpenAIEndpointDescriptor>();
        var options = provider.GetRequiredService<OpenAIOptions>();
        options.Endpoint = "https://provider-b.example/v1/tenanta";
        var kernelFactory = provider.GetRequiredService<IAgentKernelFactory>();
        var chatProvider = provider.GetRequiredService<IAgentChatCompletionProvider>();

        Assert.Equal("https://provider-a.example/v1/TenantA", endpoint.CanonicalEndpoint);
        Assert.Equal(endpoint.EndpointFingerprint, kernelFactory.EndpointFingerprint);
        Assert.Equal(endpoint.EndpointFingerprint, chatProvider.EndpointFingerprint);
        Assert.Same(endpoint, provider.GetRequiredService<OpenAIEndpointDescriptor>());
    }

    [Fact]
    public void AddCodingAgent_RegistersOneFrozenTransportIdentityForAllProviderComponents()
    {
        var configuration = new ConfigurationBuilder()
            .AddValidAgentSecurityDefaults()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.Endpoint)}"] =
                    "https://provider.example/v1",
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.ApiKey)}"] = "test-key",
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.EgressProxyEndpoint)}"] =
                    "HTTP://PROXY-A.Example:80/",
                [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.RequireEgressProxy)}"] = bool.TrueString
            })
            .Build();
        var services = new ServiceCollection();
        services.AddCodingAgent(configuration, runsWorker: false);
        using var provider = services.BuildServiceProvider();

        var transport = provider.GetRequiredService<OpenAITransportDescriptor>();
        var options = provider.GetRequiredService<OpenAIOptions>();
        options.EgressProxyEndpoint = "http://user:must-not-appear@proxy-b.example:8080";
        options.RequireEgressProxy = false;
        var registrations = provider.GetServices<OpenAITransportDescriptor>().ToArray();
        using var requestBodyLimit = Assert.IsType<OpenAIRequestBodyLimitHandler>(transport.CreatePrimaryHandler());
        var responseBodyLimit = Assert.IsType<OpenAIResponseBodyLimitHandler>(requestBodyLimit.InnerHandler);
        var handler = Assert.IsType<SocketsHttpHandler>(responseBodyLimit.InnerHandler);

        Assert.Single(registrations);
        Assert.Same(transport, registrations[0]);
        Assert.Equal("http://proxy-a.example", transport.CanonicalProxyEndpoint);
        Assert.True(transport.UsesEgressProxy);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.NotNull(handler.ConnectCallback);
        Assert.DoesNotContain("must-not-appear", transport.FingerprintMaterial, StringComparison.Ordinal);
    }

    private static OpenAIOptions WithIntegerOption(string propertyName, int value)
    {
        var options = new OpenAIOptions();
        switch (propertyName)
        {
            case nameof(OpenAIOptions.JsonRetryCount):
                options.JsonRetryCount = value;
                break;
            case nameof(OpenAIOptions.RequestTimeoutSeconds):
                options.RequestTimeoutSeconds = value;
                break;
            case nameof(OpenAIOptions.RetryBaseDelayMilliseconds):
                options.RetryBaseDelayMilliseconds = value;
                break;
            case nameof(OpenAIOptions.RetryMaxDelaySeconds):
                options.RetryMaxDelaySeconds = value;
                break;
            case nameof(OpenAIOptions.ModelCatalogCacheSeconds):
                options.ModelCatalogCacheSeconds = value;
                break;
            case nameof(OpenAIOptions.MaxCachedModelClients):
                options.MaxCachedModelClients = value;
                break;
            case nameof(OpenAIOptions.MaxInputTokensPerCall):
                options.MaxInputTokensPerCall = value;
                break;
            case nameof(OpenAIOptions.MaxOutputTokensPerCall):
                options.MaxOutputTokensPerCall = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(propertyName), propertyName, "Unknown OpenAI integer option.");
        }

        return options;
    }
}
