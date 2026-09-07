using CodingAgent.Api.Configuration;
using CodingAgent.Api.Jobs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class AgentJobOptionsValidationTests
{
    [Fact]
    public void DurablePollMaxBackoffShorterThanPollInterval_FailsOnStartup()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["AgentJobs:DurablePollIntervalMilliseconds"] = "30000",
            ["AgentJobs:DurablePollMaxBackoffSeconds"] = "1"
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("must not be shorter", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AgentJobs:MaxAttemptsPerLineage", "0", "must be between 1 and 100")]
    [InlineData("AgentJobs:MaxAttemptsPerLineage", "101", "must be between 1 and 100")]
    [InlineData("AgentJobs:MaxConcurrentEventStreams", "0", "must be between 1 and 4096")]
    [InlineData("AgentJobs:MaxConcurrentEventStreams", "4097", "must be between 1 and 4096")]
    [InlineData("AgentJobs:EventStreamRetryAfterSeconds", "0", "must be between 1 and 60")]
    [InlineData("AgentJobs:EventStreamRetryAfterSeconds", "61", "must be between 1 and 60")]
    [InlineData("AgentJobs:DurablePollMaxBackoffSeconds", "0", "must be between 1 and 600")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryInitialBackoffSeconds", "29", "must be between 30 and 3600")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryInitialBackoffSeconds", "3601", "must be between 30 and 3600")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryMaxBackoffSeconds", "0", "must be between 1 and 86400")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryMaxBackoffSeconds", "86401", "must be between 1 and 86400")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryMaxAttempts", "-1", "must be between 0 and 100")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryMaxAttempts", "101", "must be between 0 and 100")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryJitterRatio", "0.51", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:DeveloperReceiptSigningRecoveryJitterRatio", "NaN", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:SourceLeaseRecoveryInitialBackoffSeconds", "0", "must be between 1 and 3600")]
    [InlineData("AgentJobs:SourceLeaseRecoveryInitialBackoffSeconds", "3601", "must be between 1 and 3600")]
    [InlineData("AgentJobs:SourceLeaseRecoveryMaxBackoffSeconds", "0", "must be between 1 and 86400")]
    [InlineData("AgentJobs:SourceLeaseRecoveryMaxBackoffSeconds", "86401", "must be between 1 and 86400")]
    [InlineData("AgentJobs:SourceLeaseRecoveryMaxAttempts", "-1", "must be between 0 and 100")]
    [InlineData("AgentJobs:SourceLeaseRecoveryMaxAttempts", "101", "must be between 0 and 100")]
    [InlineData("AgentJobs:SourceLeaseRecoveryJitterRatio", "0.51", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:SourceLeaseRecoveryJitterRatio", "NaN", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:DurablePollJitterRatio", "0.51", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:WorkerAdmissionRetryJitterRatio", "0.51", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:WorkerAdmissionCheckTimeoutSeconds", "0", "must be between 1 and 60")]
    [InlineData("AgentJobs:WorkerAdmissionCheckTimeoutSeconds", "61", "must be between 1 and 60")]
    [InlineData("AgentJobs:WorkerAdmissionRefreshJitterRatio", "0.51", "must be between 0 and 0.5")]
    [InlineData("AgentJobs:ShutdownDrainSeconds", "0", "must be between 1 and 3600")]
    [InlineData("AgentJobs:ShutdownFinalizationReserveSeconds", "0", "must be between 1 and 600")]
    [InlineData("AgentJobs:CommandApprovalTtlSeconds", "0", "must be between 1 and 604800")]
    [InlineData("AgentJobs:CommandApprovalTtlSeconds", "604801", "must be between 1 and 604800")]
    public void InvalidAgentJobSetting_FailsOnStartup(
        string key,
        string value,
        string expectedMessage)
    {
        using var factory = CreateFactory(new Dictionary<string, string?> { [key] = value });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeveloperReceiptSigningRecoveryMaxBackoffShorterThanInitial_FailsOnStartup()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["AgentJobs:DeveloperReceiptSigningRecoveryInitialBackoffSeconds"] = "30",
            ["AgentJobs:DeveloperReceiptSigningRecoveryMaxBackoffSeconds"] = "29"
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(
            "must not be shorter than DeveloperReceiptSigningRecoveryInitialBackoffSeconds",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SourceLeaseRecoveryMaxBackoffShorterThanInitial_FailsOnStartup()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["AgentJobs:SourceLeaseRecoveryInitialBackoffSeconds"] = "30",
            ["AgentJobs:SourceLeaseRecoveryMaxBackoffSeconds"] = "29"
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains(
            "must not be shorter than SourceLeaseRecoveryInitialBackoffSeconds",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("5001")]
    public void InvalidEventReadBatchSize_FailsOnStartup(string value)
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["AgentJobs:EventReadBatchSize"] = value
        });

        var exception = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());

        Assert.Contains("EventReadBatchSize must be between 1 and 5000", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Worker")]
    [InlineData("Combined")]
    public void WorkerCapableHostShutdownTimeout_ReservesDrainFinalizationAndTelemetryFlushBudget(string role)
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["AgentHost:Role"] = role,
            ["AgentJobs:ShutdownDrainSeconds"] = "120",
            ["AgentJobs:ShutdownFinalizationReserveSeconds"] = "30",
            ["OpenTelemetry:Enabled"] = "true",
            ["OpenTelemetry:ShutdownFlushTimeoutMilliseconds"] = "65000"
        });
        _ = factory.CreateClient();

        var jobs = factory.Services.GetRequiredService<IOptions<AgentJobOptions>>().Value;
        var observability = factory.Services.GetRequiredService<IOptions<AgentObservabilityOptions>>().Value;
        var host = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;
        var required = TimeSpan.FromMilliseconds(
            checked(
                ((jobs.ShutdownDrainSeconds + jobs.ShutdownFinalizationReserveSeconds) * 1_000L) +
                observability.ShutdownFlushTimeoutMilliseconds));

        Assert.Equal(TimeSpan.FromSeconds(215), required);
        Assert.True(host.ShutdownTimeout >= required);
    }

    [Fact]
    public void ApiOnlyHostShutdownTimeout_ReservesTelemetryFlushWithoutWorkerDrainBudget()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["AgentHost:Role"] = "Api",
            ["AgentJobs:ShutdownDrainSeconds"] = "120",
            ["AgentJobs:ShutdownFinalizationReserveSeconds"] = "30",
            ["OpenTelemetry:Enabled"] = "true",
            ["OpenTelemetry:ShutdownFlushTimeoutMilliseconds"] = "65000"
        });
        _ = factory.CreateClient();

        var host = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;

        Assert.Equal(TimeSpan.FromSeconds(65), host.ShutdownTimeout);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        IReadOnlyDictionary<string, string?> settings)
    {
        var effectiveSettings = new Dictionary<string, string?>(settings);
        var usesSplitRole = settings.TryGetValue("AgentHost:Role", out var role) &&
            !string.Equals(role, "Combined", StringComparison.OrdinalIgnoreCase);
        if (usesSplitRole)
        {
            effectiveSettings["AgentJobs:Provider"] = "SqlServer";
            effectiveSettings["AgentJournal:Provider"] = "SqlServer";
            effectiveSettings["AgentDeploymentRoute:DevelopmentRouteSha256"] = string.Empty;
            effectiveSettings["ConnectionStrings:CodingAgent"] =
                "Server=unused;Initial Catalog=unused;";
        }

        WebApplicationFactory<Program> baseFactory = usesSplitRole
            ? new WebApplicationFactory<Program>()
            : new TestWebApplicationFactory();
        return baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            if (settings.TryGetValue("AgentHost:Role", out var configuredRole))
            {
                builder.UseSetting("AgentHost:Role", configuredRole);
                if (!string.Equals(configuredRole, "Combined", StringComparison.OrdinalIgnoreCase))
                {
                    builder.UseSetting("AgentJobs:Provider", "SqlServer");
                    builder.UseSetting("AgentJournal:Provider", "SqlServer");
                    builder.UseSetting("AgentDeploymentRoute:DevelopmentRouteSha256", string.Empty);
                    builder.UseSetting(
                        "ConnectionStrings:CodingAgent",
                        "Server=unused;Initial Catalog=unused;");
                    if (string.Equals(configuredRole, "Worker", StringComparison.OrdinalIgnoreCase))
                    {
                        TestDeploymentRouteMaterial.ConfigureMatchingDockerWorker(builder);
                    }
                    else
                    {
                        TestDeploymentRouteMaterial.ConfigureSigned(builder);
                    }

                    builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
                }
            }

            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(effectiveSettings));
        });
    }

}
