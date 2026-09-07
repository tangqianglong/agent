using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.UnitTests;

public sealed class DurableTokenBudgetConfigurationTests
{
    [Fact]
    public void AddCodingAgent_AcceptsReviewedDurableTokenBudgetDefaults()
    {
        var services = new ServiceCollection();

        services.AddCodingAgent(BuildConfiguration(), runsWorker: false);

        var agent = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(AgentOptions));
        var openAi = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(OpenAIOptions));
        Assert.NotNull(agent.ImplementationInstance);
        Assert.NotNull(openAi.ImplementationInstance);
    }

    [Theory]
    [InlineData(nameof(AgentOptions.MaxInputTokensPerRun))]
    [InlineData(nameof(AgentOptions.MaxOutputTokensPerRun))]
    [InlineData(nameof(AgentOptions.MaxTotalTokensPerRun))]
    public void AddCodingAgent_RejectsNonPositivePerRunTokenBudget(string propertyName)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [$"{AgentOptions.SectionName}:{propertyName}"] = "0"
        });
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Empty(services);
    }

    [Theory]
    [InlineData(nameof(OpenAIOptions.MaxInputTokensPerCall))]
    [InlineData(nameof(OpenAIOptions.MaxOutputTokensPerCall))]
    public void AddCodingAgent_RejectsNonPositivePerCallTokenBudget(string propertyName)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [$"{OpenAIOptions.SectionName}:{propertyName}"] = "0"
        });
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Empty(services);
    }

    [Theory]
    [InlineData(10L, 100L, 110L, 11, 1)]
    [InlineData(100L, 10L, 110L, 1, 11)]
    [InlineData(100L, 100L, 150L, 80, 80)]
    public void AddCodingAgent_RejectsPerCallReservationOutsidePerRunCeilings(
        long runInput,
        long runOutput,
        long runTotal,
        int callInput,
        int callOutput)
    {
        var configuration = BuildConfiguration(TokenConfiguration(
            runInput,
            runOutput,
            runTotal,
            callInput,
            callOutput));
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Contains("per-call token reservations", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_RejectsPerRunTotalAboveDimensionSum()
    {
        var configuration = BuildConfiguration(TokenConfiguration(10, 5, 16, 1, 1));
        var services = new ServiceCollection();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Equal(nameof(AgentOptions.MaxTotalTokensPerRun), error.ParamName);
        Assert.Empty(services);
    }

    [Fact]
    public void AddCodingAgent_RejectsPerRunDimensionSumOverflow()
    {
        var configuration = BuildConfiguration(TokenConfiguration(long.MaxValue, 1, long.MaxValue, 1, 1));
        var services = new ServiceCollection();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddCodingAgent(configuration, runsWorker: false));

        Assert.Equal(nameof(AgentOptions.MaxTotalTokensPerRun), error.ParamName);
        Assert.Empty(services);
    }

    private static IConfiguration BuildConfiguration(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var builder = new ConfigurationBuilder().AddValidAgentSecurityDefaults();
        if (overrides is not null)
            builder.AddInMemoryCollection(overrides);
        return builder.Build();
    }

    private static Dictionary<string, string?> TokenConfiguration(
        long runInput,
        long runOutput,
        long runTotal,
        int callInput,
        int callOutput) => new()
        {
            [$"{AgentOptions.SectionName}:{nameof(AgentOptions.MaxInputTokensPerRun)}"] = runInput.ToString(),
            [$"{AgentOptions.SectionName}:{nameof(AgentOptions.MaxOutputTokensPerRun)}"] = runOutput.ToString(),
            [$"{AgentOptions.SectionName}:{nameof(AgentOptions.MaxTotalTokensPerRun)}"] = runTotal.ToString(),
            [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.MaxInputTokensPerCall)}"] = callInput.ToString(),
            [$"{OpenAIOptions.SectionName}:{nameof(OpenAIOptions.MaxOutputTokensPerCall)}"] = callOutput.ToString()
        };
}
