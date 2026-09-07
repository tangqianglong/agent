using CodingAgent.Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

public sealed class CommandApprovalOperatorConfigurationTests
{
    private const string AgentApiKey = "agent-api-key-material-that-is-at-least-32-bytes";
    private const string OperatorApiKey = "operator-api-key-material-that-is-at-least-32-bytes";
    private const string ProjectScope =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OperatorActorSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly string OperatorConnectionString =
        TestProductionSqlConnectionStrings.Operator;

    [Fact]
    public void ProductionApi_AcceptsReviewedOperatorListenerContract()
    {
        using var factory = CreateFactory(_ => { });

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    [Fact]
    public void ProductionApi_WithHumanApprovalRejectsDisabledOperator()
    {
        using var factory = CreateFactory(builder =>
        {
            builder.UseSetting("AgentCommandApprovalOperator:Enabled", "false");
            builder.UseSetting("AgentOperatorListener:Enabled", "false");
            builder.UseSetting("AgentOperatorListener:ServerCertificatePath", string.Empty);
            builder.UseSetting("AgentOperatorListener:ServerPrivateKeyPath", string.Empty);
            builder.UseSetting("AgentOperatorListener:ClientCertificateAuthorityPath", string.Empty);
            builder.UseSetting("AgentOperatorListener:MaterialGenerationPath", string.Empty);
            builder.UseSetting("AgentOperatorListener:ServerCertificateDnsName", string.Empty);
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "RequireHumanApproval=true requires AgentCommandApprovalOperator:Enabled=true",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsOperatorCredentialReusedFromAgentApi()
    {
        using var factory = CreateFactory(builder =>
            builder.UseSetting("AgentCommandApprovalOperator:Credentials:0:ApiKey", AgentApiKey));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "must not reuse Agent API credentials",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsMissingOperatorConnectionString()
    {
        using var factory = CreateFactory(builder =>
            builder.UseSetting("ConnectionStrings:CodingAgentCommandApprovalOperator", string.Empty));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "requires ConnectionStrings:CodingAgentCommandApprovalOperator",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionApi_RejectsConfigurationOnlyCredentialRevocation()
    {
        using var factory = CreateFactory(builder =>
            builder.UseSetting(
                "AgentCommandApprovalOperator:CredentialRevocationMode",
                nameof(CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly)));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "Production command-approval operator API requires " +
            "AgentCommandApprovalOperator:CredentialRevocationMode=SqlServer",
            Flatten(exception),
            StringComparison.Ordinal);
    }

    [Fact]
    public void DevelopmentApi_AllowsConfigurationOnlyCredentialRevocation()
    {
        using var factory = CreateFactory(
            builder => builder.UseSetting(
                "AgentCommandApprovalOperator:CredentialRevocationMode",
                nameof(CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly)),
            "Development");

        using var client = factory.CreateClient();

        Assert.NotNull(client);
    }

    [Fact]
    public void Api_RejectsUnknownCredentialRevocationMode()
    {
        using var factory = CreateFactory(builder =>
            builder.UseSetting(
                "AgentCommandApprovalOperator:CredentialRevocationMode",
                "CachedSqlServer"));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("CredentialRevocationMode", Flatten(exception), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("121")]
    [InlineData("2147483647")]
    public void Api_RejectsUnboundedOperatorStartupBudget(string seconds)
    {
        using var factory = CreateFactory(builder =>
            builder.UseSetting("AgentCommandApprovalOperator:StartupTimeoutSeconds", seconds));
        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("AgentCommandApprovalOperator:StartupTimeoutSeconds must be between 1 and 120",
            Flatten(exception), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("90")]
    [InlineData("120")]
    public void Api_AcceptsBoundedOperatorStartupBudget(string seconds)
    {
        using var factory = CreateFactory(builder =>
            builder.UseSetting("AgentCommandApprovalOperator:StartupTimeoutSeconds", seconds));
        using var client = factory.CreateClient();
        Assert.NotNull(client);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        Action<IWebHostBuilder> mutate,
        string environment = "Production") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("AgentExecution:HostExecutablePaths:git", CanonicalGitPath);
            TestDeploymentRouteMaterial.ConfigureSigned(builder);
            if (!environment.Equals("Production", StringComparison.Ordinal))
                builder.UseSetting("AgentDeploymentRoute:DevelopmentRouteSha256", string.Empty);
            builder.UseSetting("AgentHost:Role", "Api");
            builder.UseSetting("AllowedHosts", "agent.example.com");
            builder.UseSetting("AgentApi:RequireApiKey", "true");
            builder.UseSetting("AgentApi:ApiKey", string.Empty);
            builder.UseSetting("AgentApi:Credentials:0:ApiKey", AgentApiKey);
            builder.UseSetting("AgentApi:Credentials:0:CredentialIdSha256", ComputeSha256(AgentApiKey));
            builder.UseSetting("AgentApi:Credentials:0:TenantIdSha256", new string('b', 64));
            builder.UseSetting("AgentApi:Credentials:0:PrincipalIdSha256", new string('c', 64));
            builder.UseSetting("AgentApi:Credentials:0:Scopes:0", nameof(AgentApiScope.JobsSubmit));
            builder.UseSetting("AgentApi:Credentials:0:Scopes:1", nameof(AgentApiScope.JobsRead));
            builder.UseSetting("AgentApi:Credentials:0:Scopes:2", nameof(AgentApiScope.JobsControl));
            builder.UseSetting("AgentApi:Credentials:0:Scopes:3", nameof(AgentApiScope.ConversationsRead));
            builder.UseSetting("AgentApi:Credentials:0:Scopes:4", nameof(AgentApiScope.ConversationsWrite));
            builder.UseSetting("AgentApi:EnableSynchronousRuns", "false");
            builder.UseSetting("AgentApi:RequireHumanApproval", "true");
            builder.UseSetting("AgentCommandApprovalOperator:Enabled", "true");
            builder.UseSetting("AgentManagementListener:Enabled", "true");
            builder.UseSetting(
                "AgentManagementListener:PublicPort",
                AgentManagementListenerOptions.ProductionPublicPort.ToString());
            builder.UseSetting(
                "AgentManagementListener:Port",
                AgentManagementListenerOptions.ProductionPort.ToString());
            builder.UseSetting("AgentOperatorListener:Enabled", "true");
            builder.UseSetting(
                "AgentOperatorListener:PublicPort",
                AgentOperatorListenerOptions.ProductionPublicPort.ToString());
            builder.UseSetting(
                "AgentOperatorListener:Port",
                AgentOperatorListenerOptions.ProductionOperatorPort.ToString());
            var listenerMaterialRoot = Path.Combine(
                Path.GetTempPath(),
                "coding-agent-operator-configuration-tests");
            builder.UseSetting(
                "AgentOperatorListener:ServerCertificatePath",
                Path.Combine(listenerMaterialRoot, "cert.pem"));
            builder.UseSetting(
                "AgentOperatorListener:ServerPrivateKeyPath",
                Path.Combine(listenerMaterialRoot, "key.pem"));
            builder.UseSetting(
                "AgentOperatorListener:ClientCertificateAuthorityPath",
                Path.Combine(listenerMaterialRoot, "ca.pem"));
            builder.UseSetting(
                "AgentOperatorListener:MaterialGenerationPath",
                Path.Combine(listenerMaterialRoot, "generation"));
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
            builder.UseSetting(
                "AgentCommandApprovalOperator:CredentialRevocationMode",
                nameof(CommandApprovalOperatorCredentialRevocationMode.SqlServer));
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:ApiKey",
                OperatorApiKey);
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:CredentialIdSha256",
                ComputeSha256(OperatorApiKey));
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:ActorSha256",
                OperatorActorSha256);
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:Role",
                nameof(CommandApprovalOperatorRole.Approver));
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:ProjectScopeSha256",
                ProjectScope);
            var credentialNow = DateTimeOffset.UtcNow;
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:NotBeforeUtc",
                credentialNow.AddHours(-1).ToString("O"));
            builder.UseSetting(
                "AgentCommandApprovalOperator:Credentials:0:ExpiresAtUtc",
                credentialNow.AddHours(23).ToString("O"));
            builder.UseSetting(
                "ConnectionStrings:CodingAgentCommandApprovalOperator",
                OperatorConnectionString);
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
            builder.UseSetting("OpenTelemetry:RequireExporterInProduction", "false");
            mutate(builder);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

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

