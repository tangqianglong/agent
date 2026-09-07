using System.Net;
using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.IntegrationTests;

public sealed class HostRoleStartupTests
{
    [Fact]
    public void AgentHostOptions_DefaultRole_IsUnspecified()
    {
        Assert.Equal(AgentHostRole.Unspecified, new AgentHostOptions().Role);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ProductionPolicy_RejectsMissingRole(string? configuredRole)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentHostRoleStartupPolicy.Resolve(configuredRole, isProduction: true));

        Assert.Equal(
            "Production requires AgentHost:Role to be explicitly configured as Api or Worker.",
            exception.Message);
    }

    [Fact]
    public void ProductionPolicy_RejectsCombinedRole()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentHostRoleStartupPolicy.Resolve("Combined", isProduction: true));

        Assert.Equal(
            "Production AgentHost:Role must be Api or Worker; Combined is not allowed.",
            exception.Message);
    }

    [Theory]
    [InlineData("Api", AgentHostRole.Api)]
    [InlineData("Worker", AgentHostRole.Worker)]
    public void ProductionPolicy_AcceptsSeparatedRoles(string configuredRole, AgentHostRole expected)
    {
        Assert.Equal(
            expected,
            AgentHostRoleStartupPolicy.Resolve(configuredRole, isProduction: true));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task NonProductionProgram_AllowsExplicitCombinedRole(string environment)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "CodingAgent",
            "host-role-startup-tests",
            Guid.NewGuid().ToString("N"));

        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(environment);
                builder.UseSetting("AgentHost:Role", "Combined");
                builder.UseSetting("AgentJobs:Provider", "File");
                TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
                builder.ConfigureAppConfiguration((_, configuration) =>
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["AgentHost:Role"] = "Combined",
                        ["AgentJobs:Provider"] = "File",
                        ["AgentJobs:StoragePath"] = Path.Combine(root, "jobs"),
                        ["AgentConversations:Provider"] = "File",
                        ["AgentConversations:StoragePath"] = Path.Combine(root, "conversations"),
                        ["AgentJournal:Provider"] = "Disabled",
                        ["AgentExecution:Backend"] = "Host",
                        ["AgentApi:RequireApiKey"] = "false",
                        ["OpenTelemetry:Enabled"] = "false"
                    }));
            });
            using var client = factory.CreateClient();

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ProductionProgram_RejectsMissingRoleBeforeServiceStartup()
    {
        using var factory = CreateProductionFactory(string.Empty);

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production requires AgentHost:Role to be explicitly configured as Api or Worker.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionProgram_RejectsCombinedBeforeServiceStartup()
    {
        using var factory = CreateProductionFactory("Combined");

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production AgentHost:Role must be Api or Worker; Combined is not allowed.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    private static WebApplicationFactory<Program> CreateProductionFactory(string role) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentHost:Role", role);
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AgentHost:Role"] = role
                }));
        });

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException!)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
    }
}
