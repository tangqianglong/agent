using CodingAgent.Api.Journal;
using CodingAgent.Application.Abstractions;
using CodingAgent.Infrastructure.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

public sealed class DeveloperSessionCheckpointWiringTests
{
    [Fact]
    public void FileHost_UsesLocalCheckpointAndDedicatedBaselineProvider()
    {
        using var factory = new TestWebApplicationFactory();

        var checkpointStore = Assert.IsType<LocalDeveloperSessionCheckpointStore>(
            factory.Services.GetRequiredService<IDeveloperSessionCheckpointStore>());
        Assert.Same(
            checkpointStore,
            Assert.IsType<LocalDeveloperSessionCheckpointStore>(
                factory.Services.GetRequiredService<IDeveloperSessionStepStore>()));
        Assert.IsType<DeveloperSessionBaselineFingerprintProvider>(
            factory.Services.GetRequiredService<IDeveloperSessionBaselineFingerprintProvider>());
    }

    [Fact]
    public void SqlHost_UsesSqlCheckpointWithoutLocalFallback()
    {
        using var factory = new SqlCheckpointFactory();

        var checkpointStore = Assert.IsType<SqlServerDeveloperSessionCheckpointStore>(
            factory.Services.GetRequiredService<IDeveloperSessionCheckpointStore>());
        Assert.Same(
            checkpointStore,
            factory.Services.GetRequiredService<IDeveloperSessionRunFinalizationStore>());
        Assert.IsType<SqlServerDeveloperSessionStepStore>(
            factory.Services.GetRequiredService<IDeveloperSessionStepStore>());
        Assert.IsType<DeveloperSessionBaselineFingerprintProvider>(
            factory.Services.GetRequiredService<IDeveloperSessionBaselineFingerprintProvider>());
    }

    private sealed class SqlCheckpointFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("AgentHost:Role", "Api");
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = "Api",
                    ["AgentJobs:Provider"] = "SqlServer",
                    ["AgentJournal:Provider"] = "SqlServer",
                    ["AgentConversations:Provider"] = "File",
                    ["AgentConversations:StoragePath"] = Path.Combine(
                        Path.GetTempPath(),
                        "CodingAgent",
                        "checkpoint-wiring",
                        Guid.NewGuid().ToString("N")),
                    ["ConnectionStrings:CodingAgent"] =
                        "Server=localhost,1;Database=CodingAgentWiring;User Id=unused;Password=unused;" +
                        "Encrypt=True;TrustServerCertificate=False;Connect Timeout=1",
                    ["AgentApi:RequireApiKey"] = "false",
                    ["OpenTelemetry:Enabled"] = "false"
                }));
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        }
    }
}
