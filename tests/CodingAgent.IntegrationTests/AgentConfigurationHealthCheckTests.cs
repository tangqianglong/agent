using CodingAgent.Api.Configuration;
using CodingAgent.Api.Health;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.IntegrationTests;

public sealed class AgentConfigurationHealthCheckTests
{
    [Fact]
    public async Task ProductionApiRole_DoesNotRequireWorkerModelCredential()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AllowedHosts"] = "agent.example.com",
                ["AgentJobs:Provider"] = "SqlServer",
                ["AgentConversations:Provider"] = "SqlServer",
                ["AgentJournal:Provider"] = "SqlServer"
            })
            .Build();
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Api },
            ValidProductionApiOptions(),
            new AgentSecurityOptions(),
            new AgentExecutionOptions(),
            ValidSourceMutationLockOptions(),
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = string.Empty
            },
            configuration,
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.DoesNotContain("OpenAI:ApiKey", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionApiRole_RejectsFileConversationProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AllowedHosts"] = "agent.example.com",
                ["AgentJobs:Provider"] = "SqlServer",
                ["AgentConversations:Provider"] = "File",
                ["AgentJournal:Provider"] = "SqlServer"
            })
            .Build();
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Api },
            ValidProductionApiOptions(),
            new AgentSecurityOptions(),
            new AgentExecutionOptions(),
            ValidSourceMutationLockOptions(),
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = string.Empty
            },
            configuration,
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("AgentConversations:Provider must be SqlServer", result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAI:ApiKey", result.Description, StringComparison.Ordinal);
    }


    [Fact]
    public async Task ProductionApiRole_RejectsDisabledActionJournal()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AllowedHosts"] = "agent.example.com",
                ["AgentJobs:Provider"] = "SqlServer",
                ["AgentConversations:Provider"] = "SqlServer",
                ["AgentJournal:Provider"] = "Disabled"
            })
            .Build();
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Api },
            ValidProductionApiOptions(),
            new AgentSecurityOptions(),
            new AgentExecutionOptions(),
            ValidSourceMutationLockOptions(),
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = string.Empty
            },
            configuration,
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("AgentJournal:Provider must be SqlServer", result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenAI:ApiKey", result.Description, StringComparison.Ordinal);
    }
    [Fact]
    public async Task ProductionApiRole_RejectsUnsignedWeakOrInvalidSourceBindingConfiguration()
    {
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Api },
            ValidProductionApiOptions(),
            new AgentSecurityOptions(),
            new AgentExecutionOptions(),
            new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Path,
                RequireSignedBindings = false,
                BindingSignatureHeaderName = "invalid header",
                BindingSigningKeys = ["too-short"]
            },
            new OpenAIOptions { Endpoint = "https://api.openai.example/v1" },
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("IdentityMode must be Explicit", result.Description, StringComparison.Ordinal);
        Assert.Contains("RequireSignedBindings must be enabled", result.Description, StringComparison.Ordinal);
        Assert.Contains("valid HTTP header name", result.Description, StringComparison.Ordinal);
        Assert.Contains("source-binding HMAC key", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsApiOnlySourceBindingKeys()
    {
        var sourceOptions = ValidWorkerSourceMutationLockOptions();
        sourceOptions.BindingSigningKeys = [new string('s', 32)];
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(),
            ValidHostExecutableIdentityProvider(),
            sourceOptions,
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = "worker-model-key",
                EgressProxyEndpoint = "http://egress-proxy.example:3128",
                RequireEgressProxy = true
            },
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("Worker must not configure source-binding HMAC keys", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsMissingDockerInstanceId()
    {
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(dockerInstanceId: string.Empty),
            ValidHostExecutableIdentityProvider(),
            new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit,
                RequireSignedBindings = false,
                RequireGitWorktreeCustody = true,
                GitWorktreeCustodyAcquireTimeoutSeconds = 10
            },
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = "worker-model-key",
                EgressProxyEndpoint = "http://egress-proxy.example:3128",
                RequireEgressProxy = true
            },
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("AgentExecution:DockerInstanceId", result.Description, StringComparison.Ordinal);
        Assert.Contains("stable lower-case deployment identity", result.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("leaf", "")]
    [InlineData("leaf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("leaf", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("leaf", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("spki", "")]
    [InlineData("spki", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("spki", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("spki", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public async Task ProductionWorkerRole_RejectsInvalidDockerServerPinWithoutEchoingDigest(
        string pin,
        string value)
    {
        var options = ValidWorkerExecutionOptions(
            dockerExpectedServerLeafCertificateSha256: pin == "leaf"
                ? value
                : TestDeploymentRouteMaterial.DockerExpectedServerLeafCertificateSha256,
            dockerExpectedServerPublicKeySpkiSha256: pin == "spki"
                ? value
                : TestDeploymentRouteMaterial.DockerExpectedServerPublicKeySpkiSha256);
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            options);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            pin == "leaf"
                ? "AgentExecution:DockerExpectedServerLeafCertificateSha256"
                : "AgentExecution:DockerExpectedServerPublicKeySpkiSha256",
            result.Description,
            StringComparison.Ordinal);
        Assert.DoesNotContain(TestDeploymentRouteMaterial.DockerExpectedServerLeafCertificateSha256, result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(TestDeploymentRouteMaterial.DockerExpectedServerPublicKeySpkiSha256, result.Description, StringComparison.Ordinal);
        if (value.Length >= 32)
            Assert.DoesNotContain(value, result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsMissingDockerDaemonIdentityPin()
    {
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(dockerExpectedDaemonId: string.Empty),
            ValidHostExecutableIdentityProvider(),
            new SourceMutationLockOptions
            {
                IdentityMode = SourceMutationLockIdentityMode.Explicit,
                RequireSignedBindings = false,
                RequireGitWorktreeCustody = true,
                GitWorktreeCustodyAcquireTimeoutSeconds = 10
            },
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = "worker-model-key",
                EgressProxyEndpoint = "http://egress-proxy.example:3128",
                RequireEgressProxy = true
            },
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("AgentExecution:DockerExpectedDaemonId", result.Description, StringComparison.Ordinal);
        Assert.Contains("exact Docker daemon identity", result.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NEVER")]
    [InlineData("Never")]
    public async Task ProductionWorkerRole_RejectsNonCanonicalPullPolicy(string pullPolicy)
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            ValidWorkerExecutionOptions(pullPolicy: pullPolicy));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("AgentExecution:PullPolicy must be canonical never", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsMalformedDockerDigest()
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            ValidWorkerExecutionOptions(dockerImage: "example.invalid/sandbox@sha256:x"));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("exact lowercase sha256 digest", result.Description, StringComparison.Ordinal);
    }
    [Fact]
    public async Task ProductionWorkerRole_RejectsDisabledGitWorktreeCustody()
    {
        var sourceOptions = ValidWorkerSourceMutationLockOptions();
        sourceOptions.RequireGitWorktreeCustody = false;
        var check = CreateProductionWorkerHealthCheck(sourceOptions);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "SourceMutationLock:RequireGitWorktreeCustody must be enabled in Production Worker",
            result.Description,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public async Task ProductionWorkerRole_RejectsInvalidGitWorktreeCustodyTimeout(int timeoutSeconds)
    {
        var sourceOptions = ValidWorkerSourceMutationLockOptions();
        sourceOptions.GitWorktreeCustodyAcquireTimeoutSeconds = timeoutSeconds;
        var check = CreateProductionWorkerHealthCheck(sourceOptions);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds must be between 1 and 300",
            result.Description,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public async Task ProductionWorkerRole_RejectsInvalidSqlAcquireTimeout(int timeoutSeconds)
    {
        var sourceOptions = ValidWorkerSourceMutationLockOptions();
        sourceOptions.SqlAcquireTimeoutSeconds = timeoutSeconds;
        var check = CreateProductionWorkerHealthCheck(sourceOptions);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "SourceMutationLock:SqlAcquireTimeoutSeconds must be between 1 and 300",
            result.Description,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public async Task ProductionWorkerRole_RejectsInvalidSqlCleanupTimeout(int timeoutSeconds)
    {
        var sourceOptions = ValidWorkerSourceMutationLockOptions();
        sourceOptions.SqlCleanupTimeoutSeconds = timeoutSeconds;
        var check = CreateProductionWorkerHealthCheck(sourceOptions);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "SourceMutationLock:SqlCleanupTimeoutSeconds must be between 1 and 120",
            result.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RequiresCanonicalGitExecutableMapping()
    {
        var options = ValidWorkerExecutionOptions(configureGit: false);
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            options);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("AgentExecution:HostExecutablePaths:git", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_GitIdentityFailureIsSanitized()
    {
        const string secretPath = @"C:\private\production\git.exe";
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            ValidWorkerExecutionOptions(),
            new ThrowingHostExecutableIdentityProvider(
                new IOException("could not verify " + secretPath)));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("git executable identity could not be verified", result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://user:must-not-appear@api.openai.example/v1", "user information")]
    [InlineData("https://@api.openai.example/v1", "user information")]
    [InlineData("https://api.openai.example/v1?api_key=must-not-appear", "query string")]
    [InlineData("https://api.openai.example/v1#must-not-appear", "fragment")]
    public async Task ProductionWorkerRole_RejectsAmbiguousOrSecretBearingOpenAIEndpoint(
        string endpoint,
        string expectedReason)
    {
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(),
            ValidHostExecutableIdentityProvider(),
            ValidWorkerSourceMutationLockOptions(),
            new OpenAIOptions
            {
                Endpoint = endpoint,
                ApiKey = "worker-model-key",
                EgressProxyEndpoint = "http://egress-proxy.example:3128",
                RequireEgressProxy = true
            },
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(expectedReason, result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-appear", result.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://user:must-not-appear@egress-proxy.example:3128", "credentials")]
    [InlineData("http://egress-proxy.example:3128/connect/must-not-appear", "path")]
    [InlineData("http://egress-proxy.example:3128?token=must-not-appear", "query string")]
    [InlineData("http://egress-proxy.example:3128#must-not-appear", "fragment")]
    [InlineData("socks5://egress-proxy.example:1080/must-not-appear", "HTTP or HTTPS")]
    public async Task ProductionWorkerRole_RejectsAmbiguousOrSecretBearingEgressProxy(
        string egressProxyEndpoint,
        string expectedReason)
    {
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(),
            ValidHostExecutableIdentityProvider(),
            ValidWorkerSourceMutationLockOptions(),
            new OpenAIOptions
            {
                Endpoint = "https://api.openai.example/v1",
                ApiKey = "worker-model-key",
                EgressProxyEndpoint = egressProxyEndpoint,
                RequireEgressProxy = true
            },
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("OpenAI:EgressProxyEndpoint", result.Description, StringComparison.Ordinal);
        Assert.Contains(expectedReason, result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-appear", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_UsesFrozenEndpointEvidenceAfterOptionsMutation()
    {
        var options = new OpenAIOptions
        {
            Endpoint = "HTTPS://PROVIDER-A.Example:443/v1/TenantA/",
            ApiKey = "worker-model-key",
            EgressProxyEndpoint = "http://egress-proxy.example:3128",
            RequireEgressProxy = true
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transport = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(),
            ValidHostExecutableIdentityProvider(),
            new FixedDockerExecutableIdentityProvider(),
            ValidWorkerSourceMutationLockOptions(),
            options,
            endpoint,
            transport,
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        options.Endpoint = "https://user:must-not-appear@provider-b.example/v1";
        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.DoesNotContain("must-not-appear", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_UsesFrozenTransportEvidenceAfterOptionsMutation()
    {
        var options = new OpenAIOptions
        {
            Endpoint = "https://api.openai.example/v1",
            ApiKey = "worker-model-key",
            EgressProxyEndpoint = "HTTP://EGRESS-PROXY-A.Example:80/",
            RequireEgressProxy = true
        };
        var endpoint = OpenAIEndpointPolicy.Resolve(options.Endpoint);
        var transport = OpenAITransportPolicy.Resolve(
            options.EgressProxyEndpoint,
            options.RequireEgressProxy);
        var check = new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            ValidWorkerExecutionOptions(),
            ValidHostExecutableIdentityProvider(),
            new FixedDockerExecutableIdentityProvider(),
            ValidWorkerSourceMutationLockOptions(),
            options,
            endpoint,
            transport,
            ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));

        options.EgressProxyEndpoint = "http://user:must-not-appear@egress-proxy-b.example:8080";
        options.RequireEgressProxy = false;
        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("http://egress-proxy-a.example", transport.CanonicalProxyEndpoint);
        Assert.DoesNotContain("must-not-appear", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RequiresExplicitDurableTokenBudgetConfiguration()
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            configuration: ValidProductionConfiguration(
                new KeyValuePair<string, string?>("Agent:MaxInputTokensPerRun", null)));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "Agent:MaxInputTokensPerRun must be explicitly configured for a Production Worker",
            result.Description,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Agent:MaxInputTokensPerRun", "0", "Agent:MaxInputTokensPerRun must be positive")]
    [InlineData("Agent:MaxOutputTokensPerRun", "-1", "Agent:MaxOutputTokensPerRun must be positive")]
    [InlineData("Agent:MaxTotalTokensPerRun", "0", "Agent:MaxTotalTokensPerRun must be positive")]
    public async Task ProductionWorkerRole_RejectsNonPositivePerRunTokenBudgets(
        string key,
        string value,
        string expectedFailure)
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            configuration: ValidProductionConfiguration(
                new KeyValuePair<string, string?>(key, value)));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(expectedFailure, result.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 32_768, "OpenAI:MaxInputTokensPerCall must be positive")]
    [InlineData(1_000_000, 0, "OpenAI:MaxOutputTokensPerCall must be positive")]
    public async Task ProductionWorkerRole_RejectsNonPositivePerCallTokenBudgets(
        int maxInputTokensPerCall,
        int maxOutputTokensPerCall,
        string expectedFailure)
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            openAiOptions: ValidWorkerOpenAIOptions(
                maxInputTokensPerCall,
                maxOutputTokensPerCall));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(expectedFailure, result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsPerCallTokenBudgetAbovePerRunCeiling()
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            openAiOptions: ValidWorkerOpenAIOptions(32_000_001, 32_768));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "OpenAI per-call token reservations must fit every corresponding durable per-run ceiling",
            result.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsRunTotalAboveInputAndOutputSum()
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            configuration: ValidProductionConfiguration(
                new KeyValuePair<string, string?>("Agent:MaxTotalTokensPerRun", "33048577")));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "Agent:MaxTotalTokensPerRun cannot exceed the sum",
            result.Description,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionWorkerRole_RejectsRunTokenBudgetOverflow()
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            configuration: ValidProductionConfiguration(
                new KeyValuePair<string, string?>("Agent:MaxInputTokensPerRun", long.MaxValue.ToString())));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(
            "durable token budget configuration overflows the supported 64-bit accounting range",
            result.Description,
            StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("")]
    [InlineData(";")]
    [InlineData("*")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]")]
    [InlineData("agent.example.com;*")]
    public async Task ProductionHealth_RejectsUnsafeAllowedHostsWithTheStartupPolicyMessage(
        string allowedHosts)
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            configuration: ValidProductionConfiguration(
                new KeyValuePair<string, string?>("AllowedHosts", allowedHosts)));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains(AgentAllowedHostsStartupPolicy.RejectionMessage, result.Description, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(allowedHosts))
            Assert.DoesNotContain(allowedHosts, AgentAllowedHostsStartupPolicy.RejectionMessage, StringComparison.Ordinal);
    }
    [Fact]
    public async Task ProductionWorkerRole_RejectsDirectModelProviderEgress()
    {
        var check = CreateProductionWorkerHealthCheck(
            ValidWorkerSourceMutationLockOptions(),
            egressProxyEndpoint: null);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("OpenAI:EgressProxyEndpoint", result.Description, StringComparison.Ordinal);
    }

    private static AgentConfigurationHealthCheck CreateProductionWorkerHealthCheck(
        SourceMutationLockOptions sourceOptions,
        AgentExecutionOptions? executionOptions = null,
        IHostExecutableIdentityProvider? hostExecutableIdentityProvider = null,
        IDockerExecutableIdentityProvider? dockerExecutableIdentityProvider = null,
        string? egressProxyEndpoint = "http://egress-proxy.example:3128",
        OpenAIOptions? openAiOptions = null,
        IConfiguration? configuration = null)
    {
        var execution = executionOptions ?? ValidWorkerExecutionOptions();
        return new AgentConfigurationHealthCheck(
            new AgentHostOptions { Role = AgentHostRole.Worker },
            new AgentApiOptions(),
            new AgentSecurityOptions { AllowedWorkspaceRoots = [Path.GetTempPath()] },
            execution,
            hostExecutableIdentityProvider ?? ValidHostExecutableIdentityProvider(),
            dockerExecutableIdentityProvider ?? new FixedDockerExecutableIdentityProvider(
                TestDockerExecutableIdentity.Create(execution.DockerExecutable)),
            sourceOptions,
            openAiOptions ?? ValidWorkerOpenAIOptions(egressProxyEndpoint: egressProxyEndpoint),
            configuration ?? ValidProductionConfiguration(),
            new TestWebHostEnvironment(Environments.Production));
    }

    private static OpenAIOptions ValidWorkerOpenAIOptions(
        int maxInputTokensPerCall = 1_000_000,
        int maxOutputTokensPerCall = 32_768,
        string? egressProxyEndpoint = "http://egress-proxy.example:3128") => new()
        {
            Endpoint = "https://api.openai.example/v1",
            ApiKey = "worker-model-key",
            EgressProxyEndpoint = egressProxyEndpoint,
            RequireEgressProxy = true,
            MaxInputTokensPerCall = maxInputTokensPerCall,
            MaxOutputTokensPerCall = maxOutputTokensPerCall
        };
    private static AgentExecutionOptions ValidWorkerExecutionOptions(
        string? dockerImage = null,
        string pullPolicy = "never",
        string dockerInstanceId = "production-worker-tests",
        string dockerExpectedDaemonId = "production-daemon-tests",
        bool configureGit = true,
        string? dockerExpectedServerLeafCertificateSha256 = null,
        string? dockerExpectedServerPublicKeySpkiSha256 = null) => new()
        {
            Backend = "Docker",
            DockerExecutable = TestDockerExecutableIdentity.CanonicalPath,
            DockerHost = "tcp://docker-sandbox.coding-agent.svc.cluster.local:2376",
            DockerTlsCaCertificatePath = "/var/run/secrets/coding-agent/docker-client/ca.pem",
            DockerTlsClientCertificatePath = "/var/run/secrets/coding-agent/docker-client/cert.pem",
            DockerTlsClientKeyPath = "/var/run/secrets/coding-agent/docker-client/key.pem",
            DockerCliConfigDirectory = "/opt/coding-agent/docker-cli-empty",
            DockerImage = dockerImage ?? "example.invalid/sandbox@sha256:" + new string('a', 64),
            DockerInstanceId = dockerInstanceId,
            DockerExpectedDaemonId = dockerExpectedDaemonId,
            DockerExpectedServerLeafCertificateSha256 =
                dockerExpectedServerLeafCertificateSha256 ??
                TestDeploymentRouteMaterial.DockerExpectedServerLeafCertificateSha256,
            DockerExpectedServerPublicKeySpkiSha256 =
                dockerExpectedServerPublicKeySpkiSha256 ??
                TestDeploymentRouteMaterial.DockerExpectedServerPublicKeySpkiSha256,
            HostExecutablePaths = configureGit
                ? new Dictionary<string, string> { ["git"] = VerifiedGitPath }
                : new Dictionary<string, string>(),
            ContainerUser = "1654:1654",
            ReadOnlyRootFileSystem = true,
            PullPolicy = pullPolicy,
            NetworkMode = "none",
            RestoreNetworkMode = "none"
        };

    private static string VerifiedGitPath => OperatingSystem.IsWindows()
        ? @"C:\Program Files\Git\cmd\git.exe"
        : "/usr/bin/git";

    private static IHostExecutableIdentityProvider ValidHostExecutableIdentityProvider() =>
        new FixedHostExecutableIdentityProvider(new HostExecutableIdentity(
            "git",
            VerifiedGitPath,
            new string('a', 64),
            new string('b', 64),
            1_234_567));

    private static AgentApiOptions ValidProductionApiOptions() => new()
    {
        RequireApiKey = true,
        RequireHumanApproval = true,
        Credentials =
        [
            new AgentApiCredentialOptions
            {
                ApiKey = new string('a', 32),
                CredentialIdSha256 = new string('b', 64),
                TenantIdSha256 = new string('c', 64),
                PrincipalIdSha256 = new string('d', 64),
                Scopes = AgentApiOptions.AllScopes.ToList()
            }
        ]
    };

    private static SourceMutationLockOptions ValidWorkerSourceMutationLockOptions() => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        RequireSignedBindings = false,
        SqlAcquireTimeoutSeconds = 30,
        SqlCleanupTimeoutSeconds = 15,
        RequireGitWorktreeCustody = true,
        GitWorktreeCustodyAcquireTimeoutSeconds = 10
    };

    private static SourceMutationLockOptions ValidSourceMutationLockOptions() => new()
    {
        IdentityMode = SourceMutationLockIdentityMode.Explicit,
        RequireSignedBindings = true,
        BindingSigningKeys = [new string('s', 32)]
    };

    private static IConfiguration ValidProductionConfiguration(
        params KeyValuePair<string, string?>[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "agent.example.com",
            ["AgentJobs:Provider"] = "SqlServer",
            ["AgentConversations:Provider"] = "SqlServer",
            ["AgentJournal:Provider"] = "SqlServer",
            ["Agent:MaxInputTokensPerRun"] = "32000000",
            ["Agent:MaxOutputTokensPerRun"] = "1048576",
            ["Agent:MaxTotalTokensPerRun"] = "33048576",
            ["OpenAI:MaxInputTokensPerCall"] = "1000000",
            ["OpenAI:MaxOutputTokensPerCall"] = "32768"
        };
        foreach (var pair in overrides)
            values[pair.Key] = pair.Value;

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private sealed class FixedHostExecutableIdentityProvider(HostExecutableIdentity identity)
        : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => identity;
    }

    private sealed class ThrowingHostExecutableIdentityProvider(Exception exception)
        : IHostExecutableIdentityProvider
    {
        public HostExecutableIdentity ResolveAndVerify(string executable) => throw exception;
    }

    private sealed class TestWebHostEnvironment(string environmentName) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "CodingAgent.IntegrationTests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = environmentName;
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}




