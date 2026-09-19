using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CodingAgent.IntegrationTests;

public sealed class LocalSystemdWebRootTests
{
    [Fact]
    public async Task ApiUnit_SeparateCredentialRootStillServesPublishedConsole()
    {
        var builder = CreateBuilderFromApiUnit();
        Assert.Equal(Environments.Production, builder.Environment.EnvironmentName);
        Assert.True(builder.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists,
            "The private credential content root must not hide the immutable console web root.");

        await using var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapFallbackToFile("index.html");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(deadline.Token);
        using var client = app.GetTestClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        foreach (var (request, asset) in new[]
                 { ("/", "index.html"), ("/app.js", "app.js"), ("/styles.css", "styles.css") })
        {
            using var response = await client.GetAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var expected = await File.ReadAllBytesAsync(
                RepositoryTestPaths.GetRepositoryFile("src", "CodingAgent.Api", "wwwroot", asset),
                deadline.Token);
            Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync(deadline.Token));
        }
        await app.StopAsync(deadline.Token);
    }

    [Fact]
    public async Task ApiUnit_DoesNotServePrivateContentRootFiles()
    {
        var builder = CreateBuilderFromApiUnit();
        // An existing, nonsecret JSON is the credential-root canary. No secret or fixture is created.
        Assert.True(builder.Environment.ContentRootFileProvider.GetFileInfo("global.json").Exists);
        Assert.False(builder.Environment.WebRootFileProvider.GetFileInfo("global.json").Exists);
        Assert.NotEqual(builder.Environment.ContentRootPath, builder.Environment.WebRootPath);
        await using var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapFallbackToFile("index.html");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(deadline.Token);
        using var client = app.GetTestClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        foreach (var request in new[] { "/global.json", "/appsettings.json", "/appsettings.Production.json" })
        {
            using var response = await client.GetAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        await app.StopAsync(deadline.Token);
    }

    private static WebApplicationBuilder CreateBuilderFromApiUnit()
    {
        var unit = File.ReadAllLines(RepositoryTestPaths.GetRepositoryFile(
            "deploy", "local-systemd", "coding-agent-api.service"));
        var command = Assert.Single(unit, line => line.StartsWith("ExecStart=", StringComparison.Ordinal));
        const string entrypoint = "ExecStart=/usr/bin/dotnet /opt/coding-agent/app/CodingAgent.Api.dll ";
        Assert.StartsWith(entrypoint, command, StringComparison.Ordinal);
        var contentRoot = RepositoryTestPaths.FindRepositoryRoot();
        var webRoot = RepositoryTestPaths.GetRepositoryDirectory("src", "CodingAgent.Api", "wwwroot");
        // Read only the formal unit's argv. Map its two Linux roots to existing read-only source
        // directories, without executing systemd, Program, SQL, certificates or a TCP listener.
        // Production disables development static-web-assets discovery that could mask this defect.
        var args = command[entrypoint.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value switch
            {
                "--contentRoot=%d" => $"--contentRoot={contentRoot}",
                "--webroot=/opt/coding-agent/app/wwwroot" => $"--webroot={webRoot}",
                _ => value
            }).ToArray();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(LocalSystemdWebRootTests).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        return builder;
    }
}
