using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CodingAgent.IntegrationTests;

public sealed class ProductionHostConfigurationTests
{
    private const string CommandApprovalProjectScope =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void ProductionApi_RejectsDisabledApiKeyBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            builder.UseSetting("AgentHost:Role", "Api");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentApi:RequireApiKey", "false");
            builder.UseSetting("AgentApi:EnableSynchronousRuns", "false");
            builder.UseSetting("AgentApi:RequireHumanApproval", "true");
            ConfigureCommandApprovalOperatorCredential(builder, new string('o', 40));
            ConfigureOperatorListener(builder);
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
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production API requires AgentApi:RequireApiKey=true",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsLegacyUnscopedApiKeyConfiguration()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentApi:ApiKey", new string('l', 40));
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production API requires complete scoped AgentApi:Credentials and rejects legacy AgentApi:ApiKey/ApiKeys",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHost_RejectsDisabledActionJournalBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            builder.UseSetting("AgentHost:Role", "Api");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentApi:RequireApiKey", "true");
            ConfigureAgentApiCredential(builder, new string('k', 40));
            builder.UseSetting("AgentApi:EnableSynchronousRuns", "false");
            builder.UseSetting("AgentApi:RequireHumanApproval", "true");
            ConfigureCommandApprovalOperatorCredential(builder, new string('o', 40));
            ConfigureOperatorListener(builder);
            builder.UseSetting(
                "ConnectionStrings:CodingAgentCommandApprovalOperator",
                TestProductionSqlConnectionStrings.Operator);
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "Disabled");
            builder.UseSetting("ConnectionStrings:CodingAgent", TestProductionSqlConnectionStrings.Api);
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "true");
            builder.UseSetting("SourceMutationLock:BindingSigningKeys:0", new string('s', 40));
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.UseSetting("OpenTelemetry:Otlp:Enabled", "false");
            builder.UseSetting("OpenTelemetry:Otlp:Endpoint", string.Empty);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains("Production requires AgentJournal:Provider=SqlServer", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_DockerBackendDoesNotRequireWorkerOwnershipIdentity()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            builder.UseSetting("AgentHost:Role", "Api");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentApi:RequireApiKey", "true");
            ConfigureAgentApiCredential(builder, new string('k', 40));
            builder.UseSetting("AgentApi:EnableSynchronousRuns", "false");
            builder.UseSetting("AgentApi:RequireHumanApproval", "true");
            ConfigureCommandApprovalOperatorCredential(builder, new string('o', 40));
            ConfigureOperatorListener(builder);
            builder.UseSetting(
                "ConnectionStrings:CodingAgentCommandApprovalOperator",
                TestProductionSqlConnectionStrings.Operator);
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("AgentCommitRetention:Enabled", "true");
            builder.UseSetting("ConnectionStrings:CodingAgent",
                TestProductionSqlConnectionStrings.Api);
            builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "true");
            builder.UseSetting("SourceMutationLock:BindingSigningKeys:0", new string('s', 40));
            builder.UseSetting("AgentExecution:Backend", "Docker");
            ConfigureExplicitDockerClientProfile(builder);
            builder.UseSetting("AgentExecution:DockerInstanceId", string.Empty);
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        using var client = factory.CreateClient();

        Assert.NotNull(client);
        Assert.NotNull(factory.Services.GetRequiredService<AgentJobManager>());
        var registrations = factory.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations;
        Assert.DoesNotContain(registrations, registration => registration.Name == "docker-daemon");
        Assert.DoesNotContain(
            registrations,
            registration => registration.Name == "worker-execution-admission");
        Assert.DoesNotContain(
            registrations,
            registration => registration.Name == "developer-receipt-authentication");
        Assert.Null(factory.Services.GetService<DeveloperReceiptAuthenticationCapabilityEvaluator>());
        Assert.Null(factory.Services.GetService<DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate>());
        Assert.Same(
            DisabledWorkerExecutionAdmissionGate.Instance,
            factory.Services.GetRequiredService<IWorkerExecutionAdmissionGate>());
    }

    [Fact]
    public void ProductionDockerWorker_RegistersDaemonReadinessCheck()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            TestDeveloperReceiptAuthenticationMaterial.Configure(builder);
            builder.UseSetting("AgentHost:Role", "Worker");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            ConfigureManagementListener(builder);
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("AgentCommitRetention:Enabled", "true");
            builder.UseSetting("ConnectionStrings:CodingAgent",
                TestProductionSqlConnectionStrings.Worker);
            builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "false");
            builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "true");
            builder.UseSetting("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds", "10");
            builder.UseSetting("AgentExecution:Backend", "Docker");
            ConfigureExplicitDockerClientProfile(builder);
            builder.UseSetting("AgentExecution:DockerImage",
                "example.invalid/sandbox@sha256:" + new string('a', 64));
            builder.UseSetting("AgentExecution:DockerInstanceId", "production-worker-tests");
            builder.UseSetting("AgentExecution:DockerExpectedDaemonId", "production-daemon-tests");
            builder.UseSetting("AgentExecution:ContainerUser", "1654:1654");
            builder.UseSetting("AgentExecution:PullPolicy", "never");
            builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
            builder.UseSetting("OpenAI:ApiKey", "worker-model-key");
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.UseSetting("DeveloperSessionCleanup:Enabled", "true");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        using var client = factory.CreateClient();
        var registrations = factory.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations;

        Assert.Contains(registrations, registration =>
            registration.Name == "deployment-route" && registration.Tags.Contains("ready"));
        Assert.Contains(registrations, registration =>
            registration.Name == "worker-execution-admission" &&
            registration.Tags.Contains("ready"));
        Assert.Contains(registrations, registration =>
            registration.Name == "docker-daemon" && registration.Tags.Contains("ready"));
        Assert.Contains(registrations, registration =>
            registration.Name == "developer-receipt-authentication" &&
            registration.Tags.Contains("ready"));
        Assert.NotNull(
            factory.Services.GetRequiredService<DeveloperReceiptAuthenticationCapabilityEvaluator>());
        Assert.NotNull(
            factory.Services.GetRequiredService<DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate>());
        Assert.IsType<BoundedWorkerExecutionAdmissionGate>(
            factory.Services.GetRequiredService<IWorkerExecutionAdmissionGate>());
    }

    [Fact]
    public void ProductionApi_RejectsDisabledCommitRetentionBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentCommitRetention:Enabled", "false");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production hosts require AgentCommitRetention:Enabled=true",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsDisabledCommitRetentionBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentCommitRetention:Enabled", "false");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production hosts require AgentCommitRetention:Enabled=true",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsDeveloperReceiptExpirationWarningDrift()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting(
                "DeveloperReceiptAuthentication:ExpirationWarningSeconds",
                "86400");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production DeveloperReceiptAuthentication requires ExpirationWarningSeconds=604800",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsCommandAuthorizationFallbackOtherThanDeny()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentCommandAuthorization:DefaultDisposition", "Allow");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production Worker command authorization must default deny",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsUnclassifiedCanonicalCommandVerb()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting(
                "AgentCommandAuthorization:Rules:dotnet:AllowVerbs",
                "restore,build,test,format,--info");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "classify every canonical dotnet/git verb exactly once",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsOverlappingCommandVerbClassifications()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting(
                "AgentCommandAuthorization:Rules:dotnet:RequireApprovalVerbs",
                "test");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "AgentCommandAuthorization exact-verb policy is invalid",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_ResolvesConfiguredCommandAuthorizationPolicy()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var policy = factory.Services.GetRequiredService<ICommandAuthorizationPolicy>();

        var configured = Assert.IsType<ConfiguredCommandAuthorizationPolicy>(policy);
        Assert.Equal(
            CommandAuthorizationDisposition.Deny,
            configured.Evaluate(new ShellCommand("powershell", ["invoke"], Path.GetTempPath())).Disposition);
    }

    [Theory]
    [InlineData("NEVER")]
    [InlineData("Never")]
    public void ProductionWorker_RejectsNonCanonicalPullPolicyBeforeServingTraffic(string pullPolicy)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentExecution:PullPolicy", pullPolicy);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AgentExecution:PullPolicy", Flatten(exception), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(InvalidProductionDockerImages))]
    public void ProductionWorker_RejectsMalformedDockerDigestBeforeServingTraffic(string dockerImage)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentExecution:DockerImage", dockerImage);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("exact lowercase sha256 digest", Flatten(exception), StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("")]
    [InlineData("bin/git")]
    public void ProductionWorker_RejectsMissingOrNonCanonicalGitExecutablePathBeforeServingTraffic(
        string gitPath)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", gitPath);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AgentExecution:HostExecutablePaths", Flatten(exception), StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsNonIsolatedDotnetCapabilityBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            TestDeveloperReceiptAuthenticationMaterial.Configure(builder);
            builder.UseSetting("AgentHost:Role", "Worker");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("ConnectionStrings:CodingAgent",
                TestProductionSqlConnectionStrings.Worker);
            builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
            builder.UseSetting("AgentSecurity:CommandCapabilities:dotnet:RequireIsolation", "false");
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "false");
            builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "true");
            builder.UseSetting("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds", "10");
            builder.UseSetting("AgentExecution:Backend", "Docker");
            ConfigureExplicitDockerClientProfile(builder);
            builder.UseSetting("AgentExecution:DockerImage",
                "example.invalid/sandbox@sha256:" + new string('a', 64));
            builder.UseSetting("AgentExecution:DockerInstanceId", "production-worker-tests");
            builder.UseSetting("AgentExecution:DockerExpectedDaemonId", "production-daemon-tests");
            builder.UseSetting("AgentExecution:PullPolicy", "never");
            builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
            builder.UseSetting("OpenAI:ApiKey", "worker-model-key");
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.UseSetting("DeveloperSessionCleanup:Enabled", "true");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "canonical declarative command capability policy",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsDisabledDeveloperSessionCleanupBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            TestDeveloperReceiptAuthenticationMaterial.Configure(builder);
            builder.UseSetting("AgentHost:Role", "Worker");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("ConnectionStrings:CodingAgent",
                TestProductionSqlConnectionStrings.Worker);
            builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "false");
            builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "true");
            builder.UseSetting("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds", "10");
            builder.UseSetting("AgentExecution:Backend", "Docker");
            ConfigureExplicitDockerClientProfile(builder);
            builder.UseSetting("AgentExecution:DockerImage",
                "example.invalid/sandbox@sha256:" + new string('a', 64));
            builder.UseSetting("AgentExecution:DockerInstanceId", "production-worker-tests");
            builder.UseSetting("AgentExecution:DockerExpectedDaemonId", "production-daemon-tests");
            builder.UseSetting("AgentExecution:PullPolicy", "never");
            builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
            builder.UseSetting("OpenAI:ApiKey", "worker-model-key");
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.UseSetting("DeveloperSessionCleanup:Enabled", "false");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "Production Worker requires DeveloperSessionCleanup:Enabled=true",
            message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsMissingDockerInstanceIdBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            TestDeveloperReceiptAuthenticationMaterial.Configure(builder);
            builder.UseSetting("AgentHost:Role", "Worker");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("ConnectionStrings:CodingAgent",
                TestProductionSqlConnectionStrings.Worker);
            builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "false");
            builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "true");
            builder.UseSetting("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds", "10");
            builder.UseSetting("AgentExecution:Backend", "Docker");
            ConfigureExplicitDockerClientProfile(builder);
            builder.UseSetting("AgentExecution:DockerImage",
                "example.invalid/sandbox@sha256:" + new string('a', 64));
            builder.UseSetting("AgentExecution:DockerInstanceId", string.Empty);
            builder.UseSetting("AgentExecution:DockerExpectedDaemonId", "production-daemon-tests");
            builder.UseSetting("AgentExecution:ContainerUser", "1654:1654");
            builder.UseSetting("AgentExecution:PullPolicy", "never");
            builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
            builder.UseSetting("OpenAI:ApiKey", "worker-model-key");
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.UseSetting("DeveloperSessionCleanup:Enabled", "true");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains("AgentExecution:DockerInstanceId", message, StringComparison.Ordinal);
        Assert.Contains("shared by all Worker replicas", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsMissingExpectedDockerDaemonIdBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            TestDeveloperReceiptAuthenticationMaterial.Configure(builder);
            builder.UseSetting("AgentHost:Role", "Worker");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentJobs:Provider", "SqlServer");
            builder.UseSetting("AgentConversations:Provider", "SqlServer");
            builder.UseSetting("AgentJournal:Provider", "SqlServer");
            builder.UseSetting("ConnectionStrings:CodingAgent",
                TestProductionSqlConnectionStrings.Worker);
            builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "false");
            builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "true");
            builder.UseSetting("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds", "10");
            builder.UseSetting("AgentExecution:Backend", "Docker");
            ConfigureExplicitDockerClientProfile(builder);
            builder.UseSetting("AgentExecution:DockerImage",
                "example.invalid/sandbox@sha256:" + new string('a', 64));
            builder.UseSetting("AgentExecution:DockerInstanceId", "production-worker-tests");
            builder.UseSetting("AgentExecution:DockerExpectedDaemonId", string.Empty);
            builder.UseSetting("AgentExecution:ContainerUser", "1654:1654");
            builder.UseSetting("AgentExecution:PullPolicy", "never");
            builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
            builder.UseSetting("OpenAI:ApiKey", "worker-model-key");
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            builder.UseSetting("DeveloperSessionCleanup:Enabled", "true");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains("Production Worker requires AgentExecution:DockerExpectedDaemonId", message, StringComparison.Ordinal);
        Assert.Contains("exact Docker daemon identity", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsDisabledGitWorktreeCustodyBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "false");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "Production Worker requires SourceMutationLock:RequireGitWorktreeCustody=true",
            message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("301")]
    public void ProductionWorker_RejectsInvalidGitWorktreeCustodyTimeoutBeforeServingTraffic(string timeoutSeconds)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting(
                "SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds",
                timeoutSeconds);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds must be between 1 and 300",
            message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("301")]
    public void ProductionWorker_RejectsInvalidSqlAcquireTimeoutBeforeServingTraffic(string timeoutSeconds)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("SourceMutationLock:SqlAcquireTimeoutSeconds", timeoutSeconds);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "SourceMutationLock:SqlAcquireTimeoutSeconds must be between 1 and 300.",
            message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("121")]
    public void ProductionWorker_RejectsInvalidSqlCleanupTimeoutBeforeServingTraffic(string timeoutSeconds)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("SourceMutationLock:SqlCleanupTimeoutSeconds", timeoutSeconds);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "SourceMutationLock:SqlCleanupTimeoutSeconds must be between 1 and 120.",
            message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsInvalidSqlCleanupTimeoutBeforeHostBuildCompletes()
    {
        using var rootFactory = new DelayedHostStartWebApplicationFactory();
        using var factory = rootFactory.WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("SourceMutationLock:SqlCleanupTimeoutSeconds", "121");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.False(rootFactory.HostBuildCompleted);
        Assert.Contains(
            "SourceMutationLock:SqlCleanupTimeoutSeconds must be between 1 and 120.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_RejectsInvalidCpuLimitBeforeHostBuildCompletes()
    {
        using var rootFactory = new DelayedHostStartWebApplicationFactory();
        using var factory = rootFactory.WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentExecution:CpuLimit", "0");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.False(rootFactory.HostBuildCompleted);
        Assert.Contains(
            "AgentExecution:CpuLimit must be between 0 and 64.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ApiHost_RejectsWeakApiKeyEvenWhenAStrongKeyIsAlsoConfigured()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.UseSetting("AgentHost:Role", "Combined");
            builder.UseSetting("AgentJobs:Provider", "File");
            builder.UseSetting("AgentConversations:Provider", "File");
            builder.UseSetting("AgentApi:RequireApiKey", "true");
            builder.UseSetting("AgentApi:ApiKeys:0", new string('k', 32));
            builder.UseSetting("AgentApi:ApiKeys:1", "too-short");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "single-value API keys between 32 and 4096 UTF-8 bytes",
            message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ApiHost_RejectsWeakSourceBindingKeyEvenWhenAStrongKeyIsAlsoConfigured()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            TestDeploymentRouteMaterial.ConfigureDevelopment(builder);
            builder.UseSetting("AgentHost:Role", "Combined");
            builder.UseSetting("AgentJobs:Provider", "File");
            builder.UseSetting("AgentConversations:Provider", "File");
            builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
            builder.UseSetting("SourceMutationLock:RequireSignedBindings", "true");
            builder.UseSetting("SourceMutationLock:BindingSigningKeys:0", new string('k', 32));
            builder.UseSetting("SourceMutationLock:BindingSigningKeys:1", "too-short");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "every key must be at least 32 UTF-8 bytes",
            message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHost_RejectsReadinessHardDeadlineOtherThanSixSeconds()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentReadiness:HardDeadlineSeconds", "7");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production requires AgentReadiness:HardDeadlineSeconds=6",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHost_RejectsDisabledManagementListener()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentManagementListener:Enabled", "false");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production requires the dedicated AgentManagementListener on public port 8080 and management port 8081.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHost_RejectsManagementAndPublicPortCollision()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentManagementListener:Port", AgentManagementListenerOptions.ProductionPublicPort.ToString());
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Enabled AgentManagementListener requires distinct valid PublicPort and Port values.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsOperatorTlsHandshakeTimeoutDriftBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentOperatorListener:TlsHandshakeTimeoutSeconds", "10");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "five-second TLS handshake deadline",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsManagementAndOperatorPortCollision()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentManagementListener:Port", AgentOperatorListenerOptions.ProductionOperatorPort.ToString());
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "AgentManagementListener must share the operator public port and use a distinct management port.",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHost_RejectsNonCanonicalManagementPort()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AgentManagementListener:Port", "8082");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production requires the dedicated AgentManagementListener on public port 8080 and management port 8081.",
            Flatten(exception),
            StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("")]
    [InlineData(";")]
    [InlineData("*")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]")]
    [InlineData("agent.example.com;*")]
    public void ProductionHost_RejectsUnsafeAllowedHostsBeforeBuildingTheServiceProvider(string allowedHosts)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AllowedHosts", allowedHosts);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var flattened = Flatten(exception);

        Assert.Contains(AgentAllowedHostsStartupPolicy.RejectionMessage, flattened, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(allowedHosts))
            Assert.DoesNotContain(allowedHosts, AgentAllowedHostsStartupPolicy.RejectionMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionHost_ExposesTheTrimmedImmutableAllowedHostsStartupSnapshot()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AllowedHosts", " agent.example.com ; *.agent.example.internal ");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });
        using var client = factory.CreateClient();

        var options = factory.Services
            .GetRequiredService<IOptions<HostFilteringOptions>>()
            .Value;

        Assert.Equal(["agent.example.com", "*.agent.example.internal"], options.AllowedHosts);
        Assert.Throws<NotSupportedException>(() => options.AllowedHosts.Add("drift.example.com"));
        Assert.False(options.AllowEmptyHosts);
        Assert.False(options.IncludeFailureMessage);
    }

    [Fact]
    public async Task ProductionHost_RejectsUnapprovedHostWithoutFrameworkFailureBody()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Host = "unapproved.example.com";

        using var response = await client.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public void ProductionDedicatedListeners_DisableSharedKestrelConnectionCap()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });
        using var client = factory.CreateClient();

        var limits = factory.Services
            .GetRequiredService<IOptions<KestrelServerOptions>>()
            .Value.Limits;

        Assert.Null(limits.MaxConcurrentConnections);
        Assert.Equal(
            AgentHttpTransportOptions.ProductionMaxConcurrentUpgradedConnections,
            limits.MaxConcurrentUpgradedConnections);
    }

    [Fact]
    public void ProductionHost_FreezesKestrelSecuritySensitiveDefaults()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });
        using var client = factory.CreateClient();

        var options = factory.Services
            .GetRequiredService<IOptions<KestrelServerOptions>>()
            .Value;

        Assert.True(options.DisableStringReuse);
        Assert.False(options.AllowResponseHeaderCompression);
        Assert.False(options.AllowSynchronousIO);
        Assert.False(options.AllowHostHeaderOverride);
        Assert.False(options.AllowAlternateSchemes);
    }

    [Theory]
    [InlineData("AgentHttpTransport:MaxRequestBodyBytes", "131071")]
    [InlineData("AgentHttpTransport:MaxRequestBufferBytes", "131071")]
    [InlineData("AgentHttpTransport:MaxResponseBufferBytes", "65535")]
    [InlineData("AgentHttpTransport:MaxRequestLineSize", "8191")]
    [InlineData("AgentHttpTransport:MaxRequestHeadersTotalSize", "16383")]
    [InlineData("AgentHttpTransport:MaxRequestHeaderCount", "63")]
    [InlineData("AgentHttpTransport:Http2MaxRequestHeaderFieldSize", "16383")]
    [InlineData("AgentHttpTransport:RequestHeadersTimeoutSeconds", "14")]
    [InlineData("AgentHttpTransport:KeepAliveTimeoutSeconds", "74")]
    [InlineData("AgentHttpTransport:MinRequestBodyDataRateBytesPerSecond", "1023")]
    [InlineData("AgentHttpTransport:MinRequestBodyDataRateGracePeriodSeconds", "9")]
    [InlineData("AgentHttpTransport:MinResponseDataRateBytesPerSecond", "1023")]
    [InlineData("AgentHttpTransport:MinResponseDataRateGracePeriodSeconds", "9")]
    [InlineData("AgentHttpTransport:MaxConcurrentConnections", "255")]
    [InlineData("AgentHttpTransport:ManagementMaxConcurrentConnections", "7")]
    [InlineData("AgentHttpTransport:OperatorMaxConcurrentConnections", "31")]
    [InlineData("AgentHttpTransport:MaxConcurrentUpgradedConnections", "1")]
    [InlineData("AgentHttpTransport:Http2MaxStreamsPerConnection", "31")]
    [InlineData("AgentHttpTransport:Http2HeaderTableSize", "1")]
    [InlineData("AgentHttpTransport:Http2MaxFrameSize", "16385")]
    [InlineData("AgentHttpTransport:Http2KeepAlivePingDelaySeconds", "29")]
    [InlineData("AgentHttpTransport:Http2KeepAlivePingTimeoutSeconds", "19")]
    [InlineData("AgentHttpTransport:Http2InitialConnectionWindowSize", "262143")]
    [InlineData("AgentHttpTransport:Http2InitialStreamWindowSize", "131071")]
    [InlineData("AgentHttpTransport:AllowResponseHeaderCompression", "true")]
    [InlineData("AgentHttpTransport:AllowSynchronousIo", "true")]
    [InlineData("AgentHttpTransport:AllowHostHeaderOverride", "true")]
    [InlineData("AgentHttpTransport:AllowAlternateSchemes", "true")]
    [InlineData("AgentHttpTransport:SocketBacklog", "127")]
    [InlineData("AgentHttpTransport:SocketMaxReadBufferBytes", "131071")]
    [InlineData("AgentHttpTransport:SocketMaxWriteBufferBytes", "65535")]
    [InlineData("AgentHttpTransport:SocketWaitForDataBeforeAllocatingBuffer", "false")]
    [InlineData("AgentHttpTransport:SocketNoDelay", "false")]
    [InlineData("AgentHttpTransport:SocketUnsafePreferInlineScheduling", "true")]
    public void ProductionHost_RejectsHttpTransportContractDrift(string setting, string value)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting(setting, value);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            $"Production requires {AgentHttpTransportOptions.ProductionContractDescription}",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionWorker_HostShutdownTimeoutCoversDrainFinalizationAndTelemetryFlush()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting("AgentJobs:ShutdownDrainSeconds", "120");
            builder.UseSetting("AgentJobs:ShutdownFinalizationReserveSeconds", "30");
            builder.UseSetting("OpenTelemetry:ShutdownFlushTimeoutMilliseconds", "65000");
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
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
    [Theory]
    [MemberData(nameof(InvalidProductionDockerServerPins))]
    public void ProductionWorker_RejectsInvalidDockerServerPinBeforeServingTraffic(
        string setting,
        string value)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionWorker(builder);
            builder.UseSetting(setting, value);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(setting, message, StringComparison.Ordinal);
        Assert.Contains("exact lowercase SHA-256 digest", message, StringComparison.Ordinal);
        Assert.DoesNotContain(TestDeploymentRouteMaterial.DockerExpectedServerLeafCertificateSha256, message, StringComparison.Ordinal);
        Assert.DoesNotContain(TestDeploymentRouteMaterial.DockerExpectedServerPublicKeySpkiSha256, message, StringComparison.Ordinal);
        if (value.Length >= 32)
            Assert.DoesNotContain(value, message, StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> InvalidProductionDockerServerPins()
    {
        const string leaf = "AgentExecution:DockerExpectedServerLeafCertificateSha256";
        const string spki = "AgentExecution:DockerExpectedServerPublicKeySpkiSha256";
        foreach (var setting in new[] { leaf, spki })
        {
            yield return [setting, string.Empty];
            yield return [setting, new string('a', 63)];
            yield return [setting, new string('A', 64)];
            yield return [setting, new string('z', 64)];
        }
    }

    public static IEnumerable<object[]> InvalidProductionDockerImages()
    {
        yield return ["example.invalid/sandbox@sha256:x"];
        yield return ["example.invalid/sandbox@sha256:" + new string('a', 63)];
        yield return ["example.invalid/sandbox@sha256:" + new string('a', 65)];
        yield return ["example.invalid/sandbox@sha256:" + new string('z', 64)];
        yield return ["example.invalid/sandbox@SHA256:" + new string('a', 64)];
        yield return ["example.invalid/sandbox@sha256:" + new string('A', 64)];
        yield return ["example.invalid/sandbox@sha256:" + new string('a', 64) + ":unexpected"];
    }
    private static void ConfigureAgentApiCredential(
        IWebHostBuilder builder,
        string apiKey)
    {
        builder.UseSetting("AgentApi:Credentials:0:ApiKey", apiKey);
        builder.UseSetting("AgentApi:Credentials:0:CredentialIdSha256", new string('c', 64));
        builder.UseSetting("AgentApi:Credentials:0:TenantIdSha256", new string('a', 64));
        builder.UseSetting("AgentApi:Credentials:0:PrincipalIdSha256", new string('b', 64));
        builder.UseSetting("AgentApi:Credentials:0:Scopes:0", nameof(AgentApiScope.JobsSubmit));
        builder.UseSetting("AgentApi:Credentials:0:Scopes:1", nameof(AgentApiScope.JobsRead));
        builder.UseSetting("AgentApi:Credentials:0:Scopes:2", nameof(AgentApiScope.JobsControl));
        builder.UseSetting("AgentApi:Credentials:0:Scopes:3", nameof(AgentApiScope.ConversationsRead));
        builder.UseSetting("AgentApi:Credentials:0:Scopes:4", nameof(AgentApiScope.ConversationsWrite));
    }

    private static void ConfigureCommandApprovalOperatorCredential(
        IWebHostBuilder builder,
        string apiKey)
    {
        var now = DateTimeOffset.UtcNow;
        builder.UseSetting(
            "AgentCommandApprovalOperator:CredentialRevocationMode",
            nameof(CommandApprovalOperatorCredentialRevocationMode.SqlServer));
        builder.UseSetting("AgentCommandApprovalOperator:Credentials:0:ApiKey", apiKey);
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:CredentialIdSha256",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(apiKey))).ToLowerInvariant());
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:ActorSha256",
            new string('a', 64));
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:Role",
            nameof(CommandApprovalOperatorRole.Approver));
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:ProjectScopeSha256",
            CommandApprovalProjectScope);
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:NotBeforeUtc",
            now.AddMinutes(-5).ToString("O"));
        builder.UseSetting(
            "AgentCommandApprovalOperator:Credentials:0:ExpiresAtUtc",
            now.AddHours(1).ToString("O"));
    }

    private static void ConfigureManagementListener(IWebHostBuilder builder)
    {
        builder.UseSetting("AgentManagementListener:Enabled", "true");
        builder.UseSetting(
            "AgentManagementListener:PublicPort",
            AgentManagementListenerOptions.ProductionPublicPort.ToString());
        builder.UseSetting(
            "AgentManagementListener:Port",
            AgentManagementListenerOptions.ProductionPort.ToString());
    }

    private static void ConfigureOperatorListener(IWebHostBuilder builder)
    {
        ConfigureManagementListener(builder);
        var materialRoot = Path.Combine(
            Path.GetTempPath(),
            "coding-agent-production-host-operator-listener");
        builder.UseSetting("AgentOperatorListener:Enabled", "true");
        builder.UseSetting(
            "AgentOperatorListener:PublicPort",
            AgentOperatorListenerOptions.ProductionPublicPort.ToString());
        builder.UseSetting(
            "AgentOperatorListener:Port",
            AgentOperatorListenerOptions.ProductionOperatorPort.ToString());
        builder.UseSetting(
            "AgentOperatorListener:TlsHandshakeTimeoutSeconds",
            AgentOperatorListenerOptions.ProductionTlsHandshakeTimeoutSeconds.ToString());
        builder.UseSetting(
            "AgentOperatorListener:ServerCertificatePath",
            Path.Combine(materialRoot, "cert.pem"));
        builder.UseSetting(
            "AgentOperatorListener:ServerPrivateKeyPath",
            Path.Combine(materialRoot, "key.pem"));
        builder.UseSetting(
            "AgentOperatorListener:ClientCertificateAuthorityPath",
            Path.Combine(materialRoot, "ca.pem"));
        builder.UseSetting(
            "AgentOperatorListener:MaterialGenerationPath",
            Path.Combine(materialRoot, "generation"));
        builder.UseSetting(
            "AgentOperatorListener:ReloadIntervalSeconds",
            AgentOperatorListenerOptions.ProductionReloadIntervalSeconds.ToString());
        builder.UseSetting(
            "AgentOperatorListener:MaximumStaleDurationSeconds",
            AgentOperatorListenerOptions.ProductionMaximumStaleDurationSeconds.ToString());
        builder.UseSetting(
            "AgentOperatorListener:ExpiryWarningSeconds",
            AgentOperatorListenerOptions.ProductionExpiryWarningSeconds.ToString());
        builder.UseSetting(
            "AgentOperatorListener:ServerCertificateDnsName",
            AgentOperatorListenerOptions.ProductionServerCertificateDnsName);
    }

    [Fact]
    public void ProductionApi_RejectsUnsafeRuntimeSqlRecoveryProfileBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting(
                "ConnectionStrings:CodingAgent",
                new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
                    TestProductionSqlConnectionStrings.Api)
                {
                    ConnectRetryCount = 1
                }.ConnectionString);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);

        Assert.Contains(
            "ConnectionStrings:CodingAgent requires Connect Retry Count=0",
            message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProductionApi_RejectsOperatorApplicationIdentityDriftBeforeServingTraffic()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ConfigureValidProductionApi(builder);
            builder.UseSetting(
                "ConnectionStrings:CodingAgentCommandApprovalOperator",
                new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
                    TestProductionSqlConnectionStrings.Operator)
                {
                    ApplicationName = "CodingAgent.Api"
                }.ConnectionString);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "ConnectionStrings:CodingAgentCommandApprovalOperator requires Application Name=" +
            "CodingAgent.CommandApprovalOperator",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    private static void ConfigureValidProductionApi(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
        TestDeploymentRouteMaterial.ConfigureSigned(builder);
        builder.UseSetting("AgentHost:Role", "Api");
        builder.UseSetting("AllowedHosts", "agent.example.com");
        builder.UseSetting("AgentApi:RequireApiKey", "true");
        ConfigureAgentApiCredential(builder, new string('k', 40));
        builder.UseSetting("AgentApi:EnableSynchronousRuns", "false");
        builder.UseSetting("AgentApi:RequireHumanApproval", "true");
        ConfigureCommandApprovalOperatorCredential(builder, new string('o', 40));
        ConfigureOperatorListener(builder);
        builder.UseSetting(
            "ConnectionStrings:CodingAgentCommandApprovalOperator",
            TestProductionSqlConnectionStrings.Operator);
        builder.UseSetting("AgentJobs:Provider", "SqlServer");
        builder.UseSetting("AgentConversations:Provider", "SqlServer");
        builder.UseSetting("AgentJournal:Provider", "SqlServer");
        builder.UseSetting("AgentCommitRetention:Enabled", "true");
        builder.UseSetting(
            "ConnectionStrings:CodingAgent",
            TestProductionSqlConnectionStrings.Api);
        builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
        builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
        builder.UseSetting("SourceMutationLock:RequireSignedBindings", "true");
        builder.UseSetting("SourceMutationLock:BindingSigningKeys:0", new string('s', 40));
        builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
    }

    private static void ConfigureValidProductionWorker(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
        TestDeploymentRouteMaterial.ConfigureSigned(builder);
        TestDeveloperReceiptAuthenticationMaterial.Configure(builder);
        builder.UseSetting("AgentHost:Role", "Worker");
        builder.UseSetting("AllowedHosts", "agent.example.com");
        ConfigureManagementListener(builder);
        builder.UseSetting("AgentJobs:Provider", "SqlServer");
        builder.UseSetting("AgentConversations:Provider", "SqlServer");
        builder.UseSetting("AgentJournal:Provider", "SqlServer");
        builder.UseSetting("AgentCommitRetention:Enabled", "true");
        builder.UseSetting(
            "ConnectionStrings:CodingAgent",
            TestProductionSqlConnectionStrings.Worker);
        builder.UseSetting("AgentSecurity:AllowedWorkspaceRoots:0", Path.GetTempPath());
        builder.UseSetting("SourceMutationLock:IdentityMode", "Explicit");
        builder.UseSetting("SourceMutationLock:RequireSignedBindings", "false");
        builder.UseSetting("SourceMutationLock:SqlAcquireTimeoutSeconds", "30");
        builder.UseSetting("SourceMutationLock:SqlCleanupTimeoutSeconds", "15");
        builder.UseSetting("SourceMutationLock:RequireGitWorktreeCustody", "true");
        builder.UseSetting("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds", "10");
        builder.UseSetting("AgentExecution:Backend", "Docker");
        ConfigureExplicitDockerClientProfile(builder);
        builder.UseSetting(
            "AgentExecution:DockerImage",
            "example.invalid/sandbox@sha256:" + new string('a', 64));
        builder.UseSetting("AgentExecution:DockerInstanceId", "production-worker-tests");
        builder.UseSetting("AgentExecution:DockerExpectedDaemonId", "production-daemon-tests");
        builder.UseSetting("AgentExecution:ContainerUser", "1654:1654");
        builder.UseSetting("AgentExecution:PullPolicy", "never");
        builder.UseSetting("AgentExecution:ReadOnlyRootFileSystem", "true");
        builder.UseSetting("AgentCommandAuthorization:DefaultDisposition", "Deny");
        builder.UseSetting(
            "AgentCommandAuthorization:Rules:dotnet:AllowVerbs",
            "restore,build,test,format,--info,--version");
        builder.UseSetting("AgentCommandAuthorization:Rules:dotnet:RequireApprovalVerbs", string.Empty);
        builder.UseSetting("AgentCommandAuthorization:Rules:dotnet:DenyVerbs", string.Empty);
        builder.UseSetting(
            "AgentCommandAuthorization:Rules:git:AllowVerbs",
            "status,diff,rev-parse,symbolic-ref,log,check-attr,grep,ls-tree,read-tree,write-tree,commit-tree,update-ref,show-ref,add,commit,worktree,branch,cherry-pick");
        builder.UseSetting("AgentCommandAuthorization:Rules:git:RequireApprovalVerbs", string.Empty);
        builder.UseSetting("AgentCommandAuthorization:Rules:git:DenyVerbs", string.Empty);
        builder.UseSetting("OpenAI:ApiKey", "worker-model-key");
        builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
        builder.UseSetting("DeveloperSessionCleanup:Enabled", "true");
    }

    private static void ConfigureExplicitDockerClientProfile(IWebHostBuilder builder)
    {
        builder.UseSetting("AgentExecution:DockerExecutable", TestDockerExecutableIdentity.CanonicalPath);
        builder.UseSetting(
            "AgentExecution:DockerHost",
            "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376");
        builder.UseSetting(
            "AgentExecution:DockerTlsCaCertificatePath",
            "/var/run/secrets/coding-agent/docker-client/ca.pem");
        builder.UseSetting(
            "AgentExecution:DockerTlsClientCertificatePath",
            "/var/run/secrets/coding-agent/docker-client/cert.pem");
        builder.UseSetting(
            "AgentExecution:DockerTlsClientKeyPath",
            "/var/run/secrets/coding-agent/docker-client/key.pem");
        builder.UseSetting(
            "AgentExecution:DockerCliConfigDirectory",
            "/opt/coding-agent/docker-cli-empty");
        builder.UseSetting(
            "AgentExecution:DockerExpectedServerLeafCertificateSha256",
            TestDeploymentRouteMaterial.DockerExpectedServerLeafCertificateSha256);
        builder.UseSetting(
            "AgentExecution:DockerExpectedServerPublicKeySpkiSha256",
            TestDeploymentRouteMaterial.DockerExpectedServerPublicKeySpkiSha256);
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



