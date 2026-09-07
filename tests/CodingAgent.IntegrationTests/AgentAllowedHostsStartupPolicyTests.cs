using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class AgentAllowedHostsStartupPolicyTests
{
    private const string KubernetesAllowedHosts =
        "coding-agent;coding-agent.coding-agent-system.svc;coding-agent-operator;" +
        "coding-agent-operator.coding-agent-system.svc;coding-agent-worker;" +
        "coding-agent-worker.coding-agent-system.svc;coding-agent.example.internal";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(";")]
    [InlineData(" ; ; ")]
    [InlineData("*")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]")]
    [InlineData("agent.example.com;*")]
    [InlineData("agent.example.com;0.0.0.0")]
    [InlineData("agent.example.com;[::]")]
    public void ProductionPolicy_RejectsMissingEmptyOrTopLevelWildcardAllowlist(string? configuredValue)
    {
        var configuration = CreateConfiguration(configuredValue);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            AgentAllowedHostsStartupPolicy.Capture(configuration, isProduction: true));

        Assert.Equal(AgentAllowedHostsStartupPolicy.RejectionMessage, exception.Message);
        if (!string.IsNullOrEmpty(configuredValue))
            Assert.DoesNotContain(configuredValue, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DevelopmentPolicy_DoesNotRequireOrOverrideAllowedHosts()
    {
        var configuration = CreateConfiguration(null);
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<HostFilteringOptions>(options =>
        {
            options.AllowedHosts = ["*"];
            options.AllowEmptyHosts = true;
            options.IncludeFailureMessage = true;
        });

        var snapshot = AgentAllowedHostsStartupPolicy.Capture(configuration, isProduction: false);
        AgentAllowedHostsStartupPolicy.Apply(services, snapshot);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HostFilteringOptions>>().Value;
        Assert.Equal(["*"], options.AllowedHosts);
        Assert.True(options.AllowEmptyHosts);
        Assert.True(options.IncludeFailureMessage);
    }

    [Fact]
    public void ProductionPolicy_AcceptsAndFreezesTheReviewedKubernetesAllowlist()
    {
        var configuration = CreateConfiguration($"  {KubernetesAllowedHosts}  ");
        var services = new ServiceCollection();
        services.AddOptions();

        var snapshot = AgentAllowedHostsStartupPolicy.Capture(configuration, isProduction: true);
        AgentAllowedHostsStartupPolicy.Apply(services, snapshot);

        using var provider = services.BuildServiceProvider();
        var options = provider
            .GetRequiredService<IOptions<HostFilteringOptions>>()
            .Value;

        Assert.Equal(KubernetesAllowedHosts.Split(';'), options.AllowedHosts);
        Assert.Throws<NotSupportedException>(() => options.AllowedHosts.Add("drift.example.com"));
        Assert.False(options.AllowEmptyHosts);
        Assert.False(options.IncludeFailureMessage);
    }

    [Fact]
    public void ProductionPolicy_PreservesStartupSnapshotAcrossConfigurationReload()
    {
        var configuration = CreateConfiguration("agent.example.com;*.example.internal");
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<HostFilteringOptions>(options =>
        {
            options.AllowedHosts = (configuration[AgentAllowedHostsStartupPolicy.ConfigurationKey] ?? "*")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            options.AllowEmptyHosts = true;
            options.IncludeFailureMessage = true;
        });
        services.AddSingleton<IOptionsChangeTokenSource<HostFilteringOptions>>(
            new ConfigurationChangeTokenSource<HostFilteringOptions>(configuration));
        var snapshot = AgentAllowedHostsStartupPolicy.Capture(configuration, isProduction: true);
        AgentAllowedHostsStartupPolicy.Apply(services, snapshot);

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<HostFilteringOptions>>();
        Assert.Equal(["agent.example.com", "*.example.internal"], monitor.CurrentValue.AllowedHosts);
        Assert.False(monitor.CurrentValue.AllowEmptyHosts);
        Assert.False(monitor.CurrentValue.IncludeFailureMessage);

        configuration[AgentAllowedHostsStartupPolicy.ConfigurationKey] = "*";
        configuration.Reload();

        Assert.Equal(["agent.example.com", "*.example.internal"], monitor.CurrentValue.AllowedHosts);
        Assert.Throws<NotSupportedException>(() => monitor.CurrentValue.AllowedHosts.Clear());
        Assert.False(monitor.CurrentValue.AllowEmptyHosts);
        Assert.False(monitor.CurrentValue.IncludeFailureMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unapproved.example.com")]
    public async Task ProductionPolicy_RejectsMissingOrUnapprovedHostWithoutFrameworkFailureBody(string host)
    {
        var configuration = CreateConfiguration("agent.example.com");
        var services = new ServiceCollection();
        services.AddOptions();
        var snapshot = AgentAllowedHostsStartupPolicy.Capture(configuration, isProduction: true);
        AgentAllowedHostsStartupPolicy.Apply(services, snapshot);

        using var provider = services.BuildServiceProvider();
        var nextCalled = false;
        var middleware = new HostFilteringMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<HostFilteringMiddleware>.Instance,
            provider.GetRequiredService<IOptionsMonitor<HostFilteringOptions>>());
        var context = new DefaultHttpContext();
        context.Request.Protocol = "HTTP/1.1";
        context.Response.Body = new MemoryStream();
        if (host.Length > 0)
            context.Request.Headers.Host = host;

        await middleware.Invoke(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Null(context.Response.ContentLength);
        Assert.Null(context.Response.ContentType);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task ProductionPolicy_RealKestrelRejectsMissingAndUnapprovedHostsWithoutBody()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(Program).Assembly.GetName().Name,
        });
        builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Configuration[AgentAllowedHostsStartupPolicy.ConfigurationKey] = "agent.example.com";
        var snapshot = AgentAllowedHostsStartupPolicy.Capture(builder.Configuration, isProduction: true);
        AgentAllowedHostsStartupPolicy.Apply(builder.Services, snapshot);
        await using var app = builder.Build();
        app.UseHostFiltering();
        app.MapGet("/health/live", () => Results.Ok());
        await app.StartAsync();

        try
        {
            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()
                ?.Addresses;
            var endpoint = new Uri(Assert.Single(addresses ?? []));

            var approvedResponse = await SendRawHostRequestAsync(
                endpoint,
                "GET /health/live HTTP/1.1\r\nHost: agent.example.com\r\nConnection: close\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200", approvedResponse, StringComparison.Ordinal);

            var missingResponse = await SendRawHostRequestAsync(
                endpoint,
                "GET /health/live HTTP/1.0\r\nConnection: close\r\n\r\n");
            AssertHostFilteringRejectedWithoutBody(missingResponse);

            var unapprovedResponse = await SendRawHostRequestAsync(
                endpoint,
                "GET /health/live HTTP/1.1\r\nHost: unapproved.example.com\r\nConnection: close\r\n\r\n");
            AssertHostFilteringRejectedWithoutBody(unapprovedResponse);
        }
        finally
        {
            await app.StopAsync();
        }
    }
    [Fact]
    public void ProductionPolicy_RejectsNullDependencies()
    {
        var configuration = CreateConfiguration("agent.example.com");

        Assert.Throws<ArgumentNullException>(() =>
            AgentAllowedHostsStartupPolicy.Capture(null!, isProduction: true));
        Assert.Throws<ArgumentNullException>(() =>
            AgentAllowedHostsStartupPolicy.Apply(null!,
                AgentAllowedHostsStartupPolicy.Capture(configuration, isProduction: true)));
    }

    private static async Task<string> SendRawHostRequestAsync(Uri endpoint, string request)
    {
        using var connection = new System.Net.Sockets.TcpClient();
        await connection.ConnectAsync(endpoint.Host, endpoint.Port, CancellationToken.None);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new MemoryStream();
        var buffer = new byte[4096];

        while (output.Length <= 64 * 1024)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, deadline.Token);
            }
            catch (IOException)
            {
                break;
            }

            if (read == 0)
                break;

            await output.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
        }

        Assert.True(output.Length <= 64 * 1024, "Kestrel response exceeded the bounded test capture.");
        return System.Text.Encoding.ASCII.GetString(output.ToArray());
    }

    private static void AssertHostFilteringRejectedWithoutBody(string response)
    {
        var headerEnd = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(headerEnd >= 0, "Kestrel response did not contain a complete HTTP header block.");
        var statusLineEnd = response.IndexOf("\r\n", StringComparison.Ordinal);
        Assert.True(statusLineEnd > 0, "Kestrel response did not contain a status line.");
        Assert.Contains(" 400 ", response[..statusLineEnd], StringComparison.Ordinal);
        Assert.Equal(string.Empty, response[(headerEnd + 4)..]);
    }
    private static IConfigurationRoot CreateConfiguration(string? allowedHosts) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [AgentAllowedHostsStartupPolicy.ConfigurationKey] = allowedHosts,
            })
            .Build();
}
