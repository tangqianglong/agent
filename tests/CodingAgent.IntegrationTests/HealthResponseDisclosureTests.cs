using System.Net;
using System.Text;
using System.Text.Json;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed class HealthResponseDisclosureTests
{
    private const string Canary = "health-private-CANARY-r583";
    private const string PrivateDiagnostic = Canary + ";Server=private-sql;Password=fixture-only;Path=/private/tenant";
    private const string Correlation = "749671893fdc43e1af67dfd23b236e74";
    private const string Deadline = "Readiness aggregate exceeded the application deadline.";

    public static IEnumerable<object[]> EndpointCases()
    {
        foreach (var path in new[] { "/health/live", "/health/ready", "/health" })
            for (var mode = 0; mode < 5; mode++)
                yield return [path, mode];
    }

    [Theory]
    [MemberData(nameof(EndpointCases))]
    public async Task PublicEndpoints_DoNotReflectThrownOrReturnedDiagnostics(string path, int mode)
    {
        // Real framework HealthCheckService plus production middleware/writer/readiness routing.
        // In-memory TestServer: no SQL, sockets, fixture directories, full Program, or external services.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHealthChecks().AddCheck("dependency", new DiagnosticCheck(mode), tags: ["live", "ready"]);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new AgentReadinessOptions());
        builder.Services.AddSingleton<IAgentReadinessCheckRunner, AgentReadinessHealthCheckRunner>();
        builder.Services.AddSingleton<AgentReadinessCoordinator>();
        await using var app = builder.Build();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<ResponseSecurityHeadersMiddleware>();
        app.MapHealthChecks("/health/live", HealthResponseWriter.ForTag("live"));
        app.MapAgentReadiness("/health/ready");
        app.MapAgentReadiness("/health");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(guard.Token);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, Correlation);
        using var response = await client.SendAsync(request, guard.Token);
        var body = await response.Content.ReadAsStringAsync(guard.Token);
        var status = mode switch { 3 => HealthStatus.Healthy, 4 => HealthStatus.Degraded, _ => HealthStatus.Unhealthy };
        var unavailable = status == HealthStatus.Unhealthy || (path != "/health/live" && status == HealthStatus.Degraded);
        Assert.Equal(unavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Correlation, Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Contains("no-transform", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        AssertPublicPayload(body, "dependency", status, PublicStatusDescription(status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrameworkControl_ThrownMessageBecomesReportDescription(bool asynchronous)
    {
        var services = new ServiceCollection();
        services.AddLogging(); // No logger provider receives the diagnostic fixture.
        services.AddHealthChecks().AddCheck("dependency", new DiagnosticCheck(asynchronous ? 1 : 0));
        await using var provider = services.BuildServiceProvider();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(guard.Token);
        var entry = report.Entries["dependency"];
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Equal(PrivateDiagnostic, entry.Description);
        Assert.Equal(PrivateDiagnostic, Assert.IsType<InvalidOperationException>(entry.Exception).Message);
    }

    [Theory]
    [InlineData(HealthStatus.Healthy, false)]
    [InlineData(HealthStatus.Degraded, false)]
    [InlineData(HealthStatus.Unhealthy, false)]
    [InlineData(HealthStatus.Healthy, true)]
    [InlineData(HealthStatus.Degraded, true)]
    [InlineData(HealthStatus.Unhealthy, true)]
    public async Task Writer_ReplacesArbitraryDescriptionsWithoutMutatingInternalReport(HealthStatus status, bool hasException)
    {
        var description = PrivateDiagnostic + new string('x', 16_384);
        var error = hasException ? new InvalidOperationException(PrivateDiagnostic) : null;
        var data = new Dictionary<string, object> { ["private-detail"] = PrivateDiagnostic };
        var entry = new HealthReportEntry(status, description, TimeSpan.FromMilliseconds(7), error, data);
        var report = new HealthReport(new Dictionary<string, HealthReportEntry> { ["dependency"] = entry }, status, TimeSpan.FromMilliseconds(9));
        var body = await WriteAsync(report);
        AssertPublicPayload(body, "dependency", status, PublicStatusDescription(status));
        Assert.True(Encoding.UTF8.GetByteCount(body) < 2_048, "Arbitrary description size must not control the public response size.");
        Assert.Equal(description, report.Entries["dependency"].Description);
        Assert.Same(error, report.Entries["dependency"].Exception);
        Assert.Equal(PrivateDiagnostic, report.Entries["dependency"].Data["private-detail"]);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(9, json.RootElement.GetProperty("durationMilliseconds").GetDouble());
        Assert.Equal(7, json.RootElement.GetProperty("checks").GetProperty("dependency").GetProperty("durationMilliseconds").GetDouble());
    }

    [Theory]
    [InlineData(Deadline)]
    [InlineData("Readiness aggregate failed closed.")]
    [InlineData("Application is stopping and readiness admission is closed.")]
    [InlineData("Readiness request capacity is exhausted.")]
    public async Task FixedCoordinatorReasons_RemainWireCompatible(string description)
    {
        var report = Report("readiness-coordinator", HealthStatus.Unhealthy, description, null);
        AssertPublicPayload(await WriteAsync(report), "readiness-coordinator", HealthStatus.Unhealthy, description);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task CoordinatorReasonAllowance_RequiresExactLowSensitivityEntryShape(int mode)
    {
        var name = mode == 0 ? "different-check" : "readiness-coordinator";
        var status = mode switch { 1 => HealthStatus.Healthy, 2 => HealthStatus.Degraded, _ => HealthStatus.Unhealthy };
        var description = mode == 4 ? Deadline + PrivateDiagnostic : Deadline;
        var error = mode == 3 ? new InvalidOperationException(PrivateDiagnostic) : null;
        AssertPublicPayload(await WriteAsync(Report(name, status, description, error)), name, status, PublicStatusDescription(status));
    }

    private static HealthReport Report(string name, HealthStatus status, string description, Exception? error) => new(
        new Dictionary<string, HealthReportEntry>
        {
            [name] = new(status, description, TimeSpan.Zero, error, new Dictionary<string, object>())
        }, status, TimeSpan.Zero);

    private static async Task<string> WriteAsync(HealthReport report)
    {
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { TraceIdentifier = Correlation };
        context.Response.Body = body;
        await HealthResponseWriter.WriteAsync(context, report);
        return Encoding.UTF8.GetString(body.ToArray());
    }

    private static void AssertPublicPayload(string body, string name, HealthStatus status, string description)
    {
        Assert.False(body.Contains(Canary, StringComparison.Ordinal), "Private diagnostic marker crossed the public health boundary.");
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal(new[] { "checks", "correlationId", "durationMilliseconds", "status" }, root.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(Correlation, root.GetProperty("correlationId").GetString());
        Assert.Equal(status.ToString(), root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("durationMilliseconds").GetDouble() >= 0);
        var entry = root.GetProperty("checks").GetProperty(name);
        Assert.Equal(new[] { "description", "durationMilliseconds", "status" }, entry.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(status.ToString(), entry.GetProperty("status").GetString());
        Assert.Equal(description, entry.GetProperty("description").GetString());
    }

    private static string PublicStatusDescription(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "Health check is healthy.",
        HealthStatus.Degraded => "Health check is degraded.",
        _ => "Health check is unhealthy."
    };

    private sealed class DiagnosticCheck(int mode) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mode == 0) throw new InvalidOperationException(PrivateDiagnostic);
            if (mode == 1) return Task.FromException<HealthCheckResult>(new InvalidOperationException(PrivateDiagnostic));
            var data = new Dictionary<string, object> { ["private-detail"] = PrivateDiagnostic };
            return Task.FromResult(mode switch
            {
                3 => HealthCheckResult.Healthy(PrivateDiagnostic, data),
                4 => HealthCheckResult.Degraded(PrivateDiagnostic, data: data),
                _ => HealthCheckResult.Unhealthy(PrivateDiagnostic, new InvalidOperationException(PrivateDiagnostic), data)
            });
        }
    }
}
