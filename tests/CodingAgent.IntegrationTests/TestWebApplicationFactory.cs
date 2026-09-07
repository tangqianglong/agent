using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace CodingAgent.IntegrationTests;

/// <summary>
/// Keeps API integration tests independent from developer user-secrets and machine-level
/// environment variables. In particular, a locally configured SQL Server provider must not
/// change tests that are intended to exercise the default file-backed API host.
/// </summary>
public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "CodingAgent",
        "integration-tests",
        Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("AgentJobs:Provider", "File");
        TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentJobs:Provider"] = "File",
                ["AgentJobs:StoragePath"] = Path.Combine(_root, "jobs"),
                ["AgentConversations:Provider"] = "File",
                ["AgentJournal:Provider"] = "Disabled",
                ["AgentConversations:StoragePath"] = Path.Combine(_root, "conversations"),
                ["AgentExecution:Backend"] = "Host",
                ["AgentApi:RequireApiKey"] = "false",
                ["AgentApi:ApiKey"] = string.Empty,
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Otlp:Enabled"] = "false",
                ["OpenTelemetry:Otlp:Endpoint"] = string.Empty,
                ["OpenTelemetry:Otlp:Headers"] = string.Empty
            }));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || !Directory.Exists(_root)) return;

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A failed best-effort cleanup must not hide the test result.
        }
        catch (UnauthorizedAccessException)
        {
            // A failed best-effort cleanup must not hide the test result.
        }
    }
}

