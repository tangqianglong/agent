using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

public sealed class AgentSubmissionAdmissionConfigurationTests
{
    private const string CommandApprovalProjectScope =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void ProductionApi_RejectsConfigurationProvider()
    {
        using var factory = CreateProductionApiFactory(builder =>
            builder.UseSetting("AgentSubmissionAdmission:Provider", "Configuration"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production API requires AgentSubmissionAdmission:Provider=SqlServer",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void SqlProvider_RejectsOpenConfigurationFallback()
    {
        using var factory = CreateProductionApiFactory(builder =>
            builder.UseSetting("AgentSubmissionAdmission:Mode", "Open"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Provider=SqlServer requires Mode=Frozen",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsAdmissionCacheTtlOverFiveSeconds()
    {
        using var factory = CreateProductionApiFactory(builder =>
            builder.UseSetting("AgentSubmissionAdmission:CacheTtlMilliseconds", "5001"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "CacheTtlMilliseconds no greater than 5000",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("0.51")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void Host_RejectsInvalidRefreshJitterRatio(string value)
    {
        using var factory = CreateProductionApiFactory(builder =>
            builder.UseSetting("AgentSubmissionAdmission:RefreshJitterRatio", value));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "RefreshJitterRatio must be between 0 and 0.5",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void SqlProvider_RejectsRefreshDeadlineShorterThanQueryTimeout()
    {
        using var factory = CreateProductionApiFactory(builder =>
            builder.UseSetting("AgentSubmissionAdmission:RefreshTimeoutSeconds", "2"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "RefreshTimeoutSeconds must be at least QueryTimeoutSeconds for SqlServer",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("61")]
    public void Host_RejectsOutOfRangeRefreshDeadline(string value)
    {
        using var factory = CreateProductionApiFactory(builder =>
            builder.UseSetting("AgentSubmissionAdmission:RefreshTimeoutSeconds", value));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "RefreshTimeoutSeconds must be between 1 and 60",
            Flatten(exception),
            StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("UnknownProvider", "Frozen")]
    [InlineData("SqlServer", "UnknownMode")]
    public void Host_RejectsUnknownAdmissionEnums(string provider, string mode)
    {
        using var factory = CreateProductionApiFactory(builder =>
        {
            builder.UseSetting("AgentSubmissionAdmission:Provider", provider);
            builder.UseSetting("AgentSubmissionAdmission:Mode", mode);
        });

        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }

    [Fact]
    public void Host_InvalidRefreshDeadlineRemainsAuthoritativeWhenEntrypointFailsBeforeFactoryObserverStarts()
    {
        using var rootFactory = new DelayedHostStartWebApplicationFactory();
        using var factory = CreateProductionApiFactory(rootFactory, builder =>
            builder.UseSetting("AgentSubmissionAdmission:RefreshTimeoutSeconds", "61"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.False(rootFactory.HostBuildCompleted);
        Assert.Contains(
            "RefreshTimeoutSeconds must be between 1 and 60",
            Flatten(exception),
            StringComparison.Ordinal);
    }
    private static WebApplicationFactory<Program> CreateProductionApiFactory(
        Action<IWebHostBuilder> mutate) =>
        CreateProductionApiFactory(new WebApplicationFactory<Program>(), mutate);

    private static WebApplicationFactory<Program> CreateProductionApiFactory(
        WebApplicationFactory<Program> rootFactory,
        Action<IWebHostBuilder> mutate) =>
        rootFactory.WithWebHostBuilder(builder => ConfigureProductionApi(builder, mutate));

    private static void ConfigureProductionApi(
        IWebHostBuilder builder,
        Action<IWebHostBuilder> mutate)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
        TestDeploymentRouteMaterial.ConfigureSigned(builder);
        builder.UseSetting("AgentHost:Role", "Api");
        builder.UseSetting("AllowedHosts", "agent.example.com");
        builder.UseSetting("AgentApi:RequireApiKey", "true");
        builder.UseSetting("AgentApi:ApiKey", new string('k', 40));
        builder.UseSetting("AgentApi:EnableSynchronousRuns", "false");
        builder.UseSetting("AgentApi:RequireHumanApproval", "true");
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:ApiKey",
            new string('o', 40));
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:Role",
            nameof(CommandApprovalOperatorRole.Approver));
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:ProjectScopeSha256",
            CommandApprovalProjectScope);
        builder.UseSetting(
            "ConnectionStrings:CodingAgentCommandApprovalOperator",
            TestProductionSqlConnectionStrings.Operator);
        builder.UseSetting("AgentJobs:Provider", "SqlServer");
        builder.UseSetting("AgentConversations:Provider", "SqlServer");
        builder.UseSetting("AgentJournal:Provider", "SqlServer");
        builder.UseSetting(
            "ConnectionStrings:CodingAgent",
            TestProductionSqlConnectionStrings.Api);
        builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
        builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
        builder.UseSetting("SourceMutationLock:RequireSignedBindings", "true");
        builder.UseSetting("SourceMutationLock:BindingSigningKeys:0", new string('s', 40));
        builder.UseSetting("AgentSubmissionAdmission:Provider", "SqlServer");
        builder.UseSetting("AgentSubmissionAdmission:Mode", "Frozen");
        builder.UseSetting("AgentSubmissionAdmission:CacheTtlMilliseconds", "2000");
        builder.UseSetting("AgentSubmissionAdmission:RefreshJitterRatio", "0.2");
        builder.UseSetting("AgentSubmissionAdmission:QueryTimeoutSeconds", "3");
        builder.UseSetting("AgentSubmissionAdmission:RefreshTimeoutSeconds", "5");
        builder.UseSetting("AgentSubmissionAdmission:RetryAfterSeconds", "30");
        builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
        mutate(builder);
        builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
    }

    private sealed class DelayedHostStartWebApplicationFactory : WebApplicationFactory<Program>
    {
        private int _hostBuildCompleted;

        public bool HostBuildCompleted => Volatile.Read(ref _hostBuildCompleted) != 0;

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = builder.Build();
            Volatile.Write(ref _hostBuildCompleted, 1);
            Thread.Sleep(TimeSpan.FromMilliseconds(250));
            host.Start();
            return host;
        }
    }

    private static string CanonicalGitPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\cmd\git.exe"
        : "/usr/bin/git";

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException!)
            messages.Add(current.Message);
        return string.Join(" | ", messages);
    }
}
