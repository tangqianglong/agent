using CodingAgent.Api.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class AgentSubmissionAdmissionOptionsValidatorTests
{
    [Theory]
    [InlineData("undefined-provider", "Provider must be Configuration or SqlServer")]
    [InlineData("undefined-mode", "Mode must be Open or Frozen")]
    [InlineData("cache-range", "CacheTtlMilliseconds must be between 100 and 60000")]
    [InlineData("production-cache", "CacheTtlMilliseconds no greater than 5000")]
    [InlineData("jitter", "RefreshJitterRatio must be between 0 and 0.5")]
    [InlineData("query-timeout", "QueryTimeoutSeconds must be between 1 and 30")]
    [InlineData("refresh-timeout", "RefreshTimeoutSeconds must be between 1 and 60")]
    [InlineData("refresh-shorter-than-query", "RefreshTimeoutSeconds must be at least QueryTimeoutSeconds")]
    [InlineData("retry-after", "RetryAfterSeconds must be between 1 and 3600")]
    [InlineData("clock-skew", "MaxFutureClockSkewSeconds must be between 0 and 300")]
    [InlineData("sql-mode", "Provider=SqlServer requires Mode=Frozen")]
    [InlineData("missing-connection", "Provider=SqlServer requires ConnectionStrings:CodingAgent")]
    [InlineData("production-provider", "Production API requires AgentSubmissionAdmission:Provider=SqlServer")]
    public void Validate_RejectsEveryProductionContractBranch(string scenario, string expectedFailure)
    {
        var options = CreateValidOptions();
        var includeConnectionString = true;

        switch (scenario)
        {
            case "undefined-provider":
                options.Provider = (AgentSubmissionAdmissionProvider)int.MaxValue;
                break;
            case "undefined-mode":
                options.Mode = (AgentSubmissionAdmissionMode)byte.MaxValue;
                break;
            case "cache-range":
                options.CacheTtlMilliseconds = 99;
                break;
            case "production-cache":
                options.CacheTtlMilliseconds = 5_001;
                break;
            case "jitter":
                options.RefreshJitterRatio = double.NaN;
                break;
            case "query-timeout":
                options.QueryTimeoutSeconds = 0;
                break;
            case "refresh-timeout":
                options.RefreshTimeoutSeconds = 61;
                break;
            case "refresh-shorter-than-query":
                options.QueryTimeoutSeconds = 3;
                options.RefreshTimeoutSeconds = 2;
                break;
            case "retry-after":
                options.RetryAfterSeconds = 0;
                break;
            case "clock-skew":
                options.MaxFutureClockSkewSeconds = 301;
                break;
            case "sql-mode":
                options.Mode = AgentSubmissionAdmissionMode.Open;
                break;
            case "missing-connection":
                includeConnectionString = false;
                break;
            case "production-provider":
                options.Provider = AgentSubmissionAdmissionProvider.Configuration;
                options.Mode = AgentSubmissionAdmissionMode.Open;
                break;
            default:
                throw new InvalidOperationException($"Unknown validation scenario: {scenario}");
        }

        var validator = CreateValidator(includeConnectionString);
        var result = validator.Validate(Options.DefaultName, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures, failure =>
            failure.Contains(expectedFailure, StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_AcceptsCompleteProductionSqlServerContract()
    {
        var validator = CreateValidator(includeConnectionString: true);

        var result = validator.Validate(Options.DefaultName, CreateValidOptions());

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_SkipsUnregisteredNamedOptions()
    {
        var validator = CreateValidator(includeConnectionString: true);
        var options = CreateValidOptions();
        options.RefreshTimeoutSeconds = 61;

        var result = validator.Validate("other", options);

        Assert.True(result.Skipped);
    }

    [Fact]
    public void ValidateConfiguration_MatchesOptionsPipelineFailureOrder()
    {
        var values = new Dictionary<string, string?>
        {
            ["AgentSubmissionAdmission:Provider"] = "SqlServer",
            ["AgentSubmissionAdmission:Mode"] = "Open",
            ["AgentSubmissionAdmission:CacheTtlMilliseconds"] = "99",
            ["AgentSubmissionAdmission:RefreshJitterRatio"] = "NaN",
            ["AgentSubmissionAdmission:QueryTimeoutSeconds"] = "31",
            ["AgentSubmissionAdmission:RefreshTimeoutSeconds"] = "0",
            ["AgentSubmissionAdmission:RetryAfterSeconds"] = "0",
            ["AgentSubmissionAdmission:MaxFutureClockSkewSeconds"] = "301"
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var validator = new AgentSubmissionAdmissionOptionsValidator(
            configuration,
            runsApi: true,
            isProduction: true);

        var preflightException = Assert.Throws<OptionsValidationException>(
            validator.ValidateConfiguration);

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IValidateOptions<AgentSubmissionAdmissionOptions>>(validator);
        services.AddOptions<AgentSubmissionAdmissionOptions>()
            .Bind(configuration.GetSection(AgentSubmissionAdmissionOptions.SectionName));
        using var provider = services.BuildServiceProvider();
        var pipelineException = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<AgentSubmissionAdmissionOptions>>().Value);

        Assert.Equal(pipelineException.OptionsName, preflightException.OptionsName);
        Assert.Equal(pipelineException.OptionsType, preflightException.OptionsType);
        Assert.Equal(pipelineException.Failures, preflightException.Failures);
    }

    [Fact]
    public void Validate_ObservesCurrentConnectionStringOnEveryEvaluation()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection()
            .Build();
        var validator = new AgentSubmissionAdmissionOptionsValidator(
            configuration,
            runsApi: true,
            isProduction: true);
        var options = CreateValidOptions();

        var missing = validator.Validate(Options.DefaultName, options);
        configuration["ConnectionStrings:CodingAgent"] =
            "Server=sql.example;Database=CodingAgent";
        var present = validator.Validate(Options.DefaultName, options);
        configuration["ConnectionStrings:CodingAgent"] = null;
        var removed = validator.Validate(Options.DefaultName, options);

        Assert.True(missing.Failed);
        Assert.Contains(missing.Failures!, failure =>
            failure.Contains("requires ConnectionStrings:CodingAgent", StringComparison.Ordinal));
        Assert.True(present.Succeeded);
        Assert.True(removed.Failed);
        Assert.Contains(removed.Failures!, failure =>
            failure.Contains("requires ConnectionStrings:CodingAgent", StringComparison.Ordinal));
    }

    private static AgentSubmissionAdmissionOptionsValidator CreateValidator(
        bool includeConnectionString)
    {
        var values = includeConnectionString
            ? new Dictionary<string, string?>
            {
                ["ConnectionStrings:CodingAgent"] = "Server=sql.example;Database=CodingAgent"
            }
            : [];
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        return new AgentSubmissionAdmissionOptionsValidator(
            configuration,
            runsApi: true,
            isProduction: true);
    }

    private static AgentSubmissionAdmissionOptions CreateValidOptions() => new()
    {
        Provider = AgentSubmissionAdmissionProvider.SqlServer,
        Mode = AgentSubmissionAdmissionMode.Frozen,
        CacheTtlMilliseconds = 2_000,
        RefreshJitterRatio = 0.2,
        QueryTimeoutSeconds = 3,
        RefreshTimeoutSeconds = 5,
        RetryAfterSeconds = 30,
        MaxFutureClockSkewSeconds = 30
    };
}
