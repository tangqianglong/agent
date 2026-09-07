using CodingAgent.Api.Configuration;
using CodingAgent.Application.Configuration;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Execution;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CodingAgent.Api.Health;

public sealed class AgentConfigurationHealthCheck : IHealthCheck
{
    private static readonly string[] DurableTokenBudgetConfigurationKeys =
    [
        "Agent:MaxInputTokensPerRun",
        "Agent:MaxOutputTokensPerRun",
        "Agent:MaxTotalTokensPerRun",
        "OpenAI:MaxInputTokensPerCall",
        "OpenAI:MaxOutputTokensPerCall"
    ];

    private readonly AgentHostOptions hostOptions;
    private readonly AgentApiOptions apiOptions;
    private readonly AgentSecurityOptions securityOptions;
    private readonly AgentExecutionOptions executionOptions;
    private readonly IHostExecutableIdentityProvider hostExecutableIdentityProvider;
    private readonly IDockerExecutableIdentityProvider dockerExecutableIdentityProvider;
    private readonly SourceMutationLockOptions sourceMutationLockOptions;
    private readonly AgentOptions agentOptions;
    private readonly OpenAIOptions openAiOptions;
    private readonly EndpointHealthEvidence endpointEvidence;
    private readonly TransportHealthEvidence transportEvidence;
    private readonly IConfiguration configuration;
    private readonly IWebHostEnvironment environment;

    public AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        OpenAIEndpointDescriptor openAiEndpoint,
        OpenAITransportDescriptor openAiTransport,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            hostExecutableIdentityProvider,
            dockerExecutableIdentityProvider,
            sourceMutationLockOptions,
            openAiOptions,
            new EndpointHealthEvidence(openAiEndpoint, null),
            new TransportHealthEvidence(openAiTransport, null),
            configuration,
            environment)
    {
    }

    public AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        OpenAIEndpointDescriptor openAiEndpoint,
        OpenAITransportDescriptor openAiTransport,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            hostExecutableIdentityProvider,
            new DockerExecutableIdentityProvider(executionOptions),
            sourceMutationLockOptions,
            openAiOptions,
            new EndpointHealthEvidence(openAiEndpoint, null),
            new TransportHealthEvidence(openAiTransport, null),
            configuration,
            environment)
    {
    }

    public AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        OpenAIEndpointDescriptor openAiEndpoint,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            new HostExecutableIdentityProvider(executionOptions),
            new DockerExecutableIdentityProvider(executionOptions),
            sourceMutationLockOptions,
            openAiOptions,
            new EndpointHealthEvidence(openAiEndpoint, null),
            CaptureTransportEvidence(openAiOptions),
            configuration,
            environment)
    {
    }

    public AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        OpenAIEndpointDescriptor openAiEndpoint,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            hostExecutableIdentityProvider,
            new DockerExecutableIdentityProvider(executionOptions),
            sourceMutationLockOptions,
            openAiOptions,
            new EndpointHealthEvidence(openAiEndpoint, null),
            CaptureTransportEvidence(openAiOptions),
            configuration,
            environment)
    {
    }

    internal AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            new HostExecutableIdentityProvider(executionOptions),
            new DockerExecutableIdentityProvider(executionOptions),
            sourceMutationLockOptions,
            openAiOptions,
            CaptureEndpointEvidence(openAiOptions.Endpoint),
            CaptureTransportEvidence(openAiOptions),
            configuration,
            environment)
    {
    }

    internal AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            hostExecutableIdentityProvider,
            new DockerExecutableIdentityProvider(executionOptions),
            sourceMutationLockOptions,
            openAiOptions,
            CaptureEndpointEvidence(openAiOptions.Endpoint),
            CaptureTransportEvidence(openAiOptions),
            configuration,
            environment)
    {
    }

    internal AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        IConfiguration configuration,
        IWebHostEnvironment environment)
        : this(
            hostOptions,
            apiOptions,
            securityOptions,
            executionOptions,
            hostExecutableIdentityProvider,
            dockerExecutableIdentityProvider,
            sourceMutationLockOptions,
            openAiOptions,
            CaptureEndpointEvidence(openAiOptions.Endpoint),
            CaptureTransportEvidence(openAiOptions),
            configuration,
            environment)
    {
    }

    private AgentConfigurationHealthCheck(
        AgentHostOptions hostOptions,
        AgentApiOptions apiOptions,
        AgentSecurityOptions securityOptions,
        AgentExecutionOptions executionOptions,
        IHostExecutableIdentityProvider hostExecutableIdentityProvider,
        IDockerExecutableIdentityProvider dockerExecutableIdentityProvider,
        SourceMutationLockOptions sourceMutationLockOptions,
        OpenAIOptions openAiOptions,
        EndpointHealthEvidence endpointEvidence,
        TransportHealthEvidence transportEvidence,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(hostOptions);
        ArgumentNullException.ThrowIfNull(apiOptions);
        ArgumentNullException.ThrowIfNull(securityOptions);
        ArgumentNullException.ThrowIfNull(executionOptions);
        ArgumentNullException.ThrowIfNull(hostExecutableIdentityProvider);
        ArgumentNullException.ThrowIfNull(dockerExecutableIdentityProvider);
        ArgumentNullException.ThrowIfNull(sourceMutationLockOptions);
        ArgumentNullException.ThrowIfNull(openAiOptions);
        ArgumentNullException.ThrowIfNull(endpointEvidence);
        ArgumentNullException.ThrowIfNull(transportEvidence);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        this.hostOptions = hostOptions;
        this.apiOptions = apiOptions;
        this.securityOptions = securityOptions;
        this.executionOptions = executionOptions;
        this.hostExecutableIdentityProvider = hostExecutableIdentityProvider;
        this.dockerExecutableIdentityProvider = dockerExecutableIdentityProvider;
        this.sourceMutationLockOptions = sourceMutationLockOptions;
        agentOptions = configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
        this.openAiOptions = openAiOptions;
        this.endpointEvidence = endpointEvidence;
        this.transportEvidence = transportEvidence;
        this.configuration = configuration;
        this.environment = environment;
    }
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();
        if (hostOptions.RunsWorker)
            ValidateWorkerWorkspaceRoots(failures);

        if (endpointEvidence.Error is not null)
            failures.Add(endpointEvidence.Error);
        if (transportEvidence.Error is not null)
            failures.Add(transportEvidence.Error);

        ValidateDurableTokenBudgetConfiguration(failures);

        if (environment.IsProduction())
        {
            if (!AgentAllowedHostsStartupPolicy.IsValidProductionValue(configuration["AllowedHosts"]))
                failures.Add(AgentAllowedHostsStartupPolicy.RejectionMessage);

            if (hostOptions.RunsApi)
                ValidateProductionApi(failures);
            if (hostOptions.RunsWorker)
            {
                ValidateProductionWorker(failures);
                ValidateExplicitProductionWorkerDurableTokenBudgetConfiguration(failures);
            }

            if (hostOptions.RunsWorker && string.IsNullOrWhiteSpace(openAiOptions.ApiKey))
                failures.Add("OpenAI:ApiKey is not configured");
            if (hostOptions.RunsWorker && transportEvidence.Descriptor?.UsesEgressProxy != true)
                failures.Add("OpenAI:EgressProxyEndpoint must be configured for a Production Worker");
            if (!(configuration["AgentJobs:Provider"] ?? "File").Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
                failures.Add("AgentJobs:Provider must be SqlServer in Production");
            if (!(configuration["AgentConversations:Provider"] ?? "File").Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
                failures.Add("AgentConversations:Provider must be SqlServer in Production");
            if (!(configuration["AgentJournal:Provider"] ?? "Disabled").Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
                failures.Add("AgentJournal:Provider must be SqlServer in Production");
        }

        return Task.FromResult(failures.Count == 0
            ? HealthCheckResult.Healthy($"Agent {hostOptions.Role} host configuration is ready.")
            : HealthCheckResult.Unhealthy(string.Join("; ", failures)));
    }

    private void ValidateDurableTokenBudgetConfiguration(List<string> failures)
    {
        if (agentOptions.MaxInputTokensPerRun <= 0)
            failures.Add("Agent:MaxInputTokensPerRun must be positive");
        if (agentOptions.MaxOutputTokensPerRun <= 0)
            failures.Add("Agent:MaxOutputTokensPerRun must be positive");
        if (agentOptions.MaxTotalTokensPerRun <= 0)
            failures.Add("Agent:MaxTotalTokensPerRun must be positive");
        if (openAiOptions.MaxInputTokensPerCall <= 0)
            failures.Add("OpenAI:MaxInputTokensPerCall must be positive");
        if (openAiOptions.MaxOutputTokensPerCall <= 0)
            failures.Add("OpenAI:MaxOutputTokensPerCall must be positive");

        long maximumRunDimensionSum;
        long maximumPerCallTotal;
        try
        {
            maximumRunDimensionSum = checked(
                agentOptions.MaxInputTokensPerRun + agentOptions.MaxOutputTokensPerRun);
            maximumPerCallTotal = checked(
                (long)openAiOptions.MaxInputTokensPerCall + openAiOptions.MaxOutputTokensPerCall);
        }
        catch (OverflowException)
        {
            failures.Add("durable token budget configuration overflows the supported 64-bit accounting range");
            return;
        }

        if (agentOptions.MaxTotalTokensPerRun > maximumRunDimensionSum)
        {
            failures.Add(
                "Agent:MaxTotalTokensPerRun cannot exceed the sum of Agent:MaxInputTokensPerRun and Agent:MaxOutputTokensPerRun");
        }

        if (openAiOptions.MaxInputTokensPerCall > agentOptions.MaxInputTokensPerRun ||
            openAiOptions.MaxOutputTokensPerCall > agentOptions.MaxOutputTokensPerRun ||
            maximumPerCallTotal > agentOptions.MaxTotalTokensPerRun)
        {
            failures.Add("OpenAI per-call token reservations must fit every corresponding durable per-run ceiling");
        }
    }

    private void ValidateExplicitProductionWorkerDurableTokenBudgetConfiguration(List<string> failures)
    {
        foreach (var key in DurableTokenBudgetConfigurationKeys)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
                failures.Add($"{key} must be explicitly configured for a Production Worker");
        }
    }
    private static TransportHealthEvidence CaptureTransportEvidence(OpenAIOptions options)
    {
        if (OpenAITransportPolicy.TryResolve(
                options.EgressProxyEndpoint,
                options.RequireEgressProxy,
                out var descriptor,
                out var error))
        {
            return new TransportHealthEvidence(descriptor!, null);
        }

        return new TransportHealthEvidence(
            null,
            error ?? "OpenAI:EgressProxyEndpoint is invalid");
    }

    private static EndpointHealthEvidence CaptureEndpointEvidence(string? configuredEndpoint)
    {
        if (OpenAIEndpointPolicy.TryResolve(configuredEndpoint, out var descriptor, out var error))
            return new EndpointHealthEvidence(descriptor!, null);

        return new EndpointHealthEvidence(null, error ?? "OpenAI:Endpoint is invalid");
    }

    private void ValidateWorkerWorkspaceRoots(List<string> failures)
    {
        if (securityOptions.AllowedWorkspaceRoots.Count == 0)
        {
            failures.Add("AgentSecurity:AllowedWorkspaceRoots is empty");
            return;
        }

        foreach (var configuredRoot in securityOptions.AllowedWorkspaceRoots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            string root;
            try
            {
                root = Path.GetFullPath(configuredRoot);
            }
            catch
            {
                failures.Add($"workspace root is invalid: {configuredRoot}");
                continue;
            }

            if (!Directory.Exists(root))
                failures.Add($"workspace root does not exist: {root}");
            if (environment.IsProduction() && Path.GetPathRoot(root)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Equals(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) == true)
                failures.Add($"filesystem root cannot be an allowed production workspace: {root}");
        }
    }

    private void ValidateProductionApi(List<string> failures)
    {
        if (!apiOptions.RequireApiKey)
            failures.Add("AgentApi:RequireApiKey must be enabled in Production");
        if (!apiOptions.RequireHumanApproval)
            failures.Add("AgentApi:RequireHumanApproval must be enabled in Production");
        if (!apiOptions.HasValidScopedCredentials())
            failures.Add(
                "Production requires complete scoped AgentApi:Credentials with unique API keys, credential IDs, " +
                "canonical tenant/principal SHA-256 identities, explicit scopes, and no legacy ApiKey/ApiKeys settings");
        if (!HttpHeaderNameValidator.IsValid(apiOptions.ApiKeyHeaderName))
            failures.Add("AgentApi:ApiKeyHeaderName must be a valid HTTP header name");
        if (!apiOptions.HasUnambiguousApiKeyHeaderName())
            failures.Add("AgentApi:ApiKeyHeaderName must not be Authorization");
        if (sourceMutationLockOptions.IdentityMode != SourceMutationLockIdentityMode.Explicit)
            failures.Add("SourceMutationLock:IdentityMode must be Explicit in Production API");
        if (!sourceMutationLockOptions.RequireSignedBindings)
            failures.Add("SourceMutationLock:RequireSignedBindings must be enabled in Production API");
        if (!HttpHeaderNameValidator.IsValid(sourceMutationLockOptions.BindingSignatureHeaderName))
            failures.Add("SourceMutationLock:BindingSignatureHeaderName must be a valid HTTP header name");
        if (!sourceMutationLockOptions.HasStrongBindingSigningKeys())
            failures.Add("every configured source-binding HMAC key must be at least 32 UTF-8 bytes");

    }

    private void ValidateProductionWorker(List<string> failures)
    {
        if (sourceMutationLockOptions.IdentityMode != SourceMutationLockIdentityMode.Explicit)
            failures.Add("SourceMutationLock:IdentityMode must be Explicit in Production Worker");
        if (sourceMutationLockOptions.GetConfiguredBindingSigningKeys().Count > 0)
            failures.Add("Production Worker must not configure source-binding HMAC keys");
        if (sourceMutationLockOptions.SqlAcquireTimeoutSeconds is
            < SourceMutationLockOptions.MinSqlAcquireTimeoutSeconds or
            > SourceMutationLockOptions.MaxSqlAcquireTimeoutSeconds)
        {
            failures.Add("SourceMutationLock:SqlAcquireTimeoutSeconds must be between 1 and 300");
        }
        if (sourceMutationLockOptions.SqlCleanupTimeoutSeconds is
            < SourceMutationLockOptions.MinSqlCleanupTimeoutSeconds or
            > SourceMutationLockOptions.MaxSqlCleanupTimeoutSeconds)
        {
            failures.Add("SourceMutationLock:SqlCleanupTimeoutSeconds must be between 1 and 120");
        }
        if (!sourceMutationLockOptions.RequireGitWorktreeCustody)
            failures.Add("SourceMutationLock:RequireGitWorktreeCustody must be enabled in Production Worker");
        if (sourceMutationLockOptions.GitWorktreeCustodyAcquireTimeoutSeconds is < 1 or > 300)
            failures.Add("SourceMutationLock:GitWorktreeCustodyAcquireTimeoutSeconds must be between 1 and 300");
        if (!executionOptions.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase))
            failures.Add("AgentExecution:Backend must be Docker in Production Worker");
        if (!executionOptions.HasValidPinnedExplicitDockerClientProfile())
            failures.Add("Production Worker requires a complete canonical explicit mTLS Docker client profile with exact server certificate pins");
        if (!AgentExecutionOptions.IsLowerSha256(executionOptions.DockerExpectedServerLeafCertificateSha256))
            failures.Add("AgentExecution:DockerExpectedServerLeafCertificateSha256 must be an exact lowercase SHA-256 digest in Production Worker");
        if (!AgentExecutionOptions.IsLowerSha256(executionOptions.DockerExpectedServerPublicKeySpkiSha256))
            failures.Add("AgentExecution:DockerExpectedServerPublicKeySpkiSha256 must be an exact lowercase SHA-256 digest in Production Worker");
        if (!AgentExecutionOptions.IsCanonicalAbsoluteDockerExecutablePath(executionOptions.DockerExecutable))
        {
            failures.Add("AgentExecution:DockerExecutable must be a canonical absolute docker executable path in Production Worker");
        }
        else
        {
            try
            {
                dockerExecutableIdentityProvider.ResolveAndVerify();
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                failures.Add("the configured Production Worker Docker executable identity could not be verified");
            }
        }
        if (!AgentExecutionOptions.IsDigestPinnedDockerImage(executionOptions.DockerImage))
            failures.Add("AgentExecution:DockerImage must contain an exact lowercase sha256 digest in Production Worker");
        if (!AgentExecutionOptions.IsValidDockerInstanceId(executionOptions.DockerInstanceId))
            failures.Add("AgentExecution:DockerInstanceId must be a stable lower-case deployment identity in Production Worker");
        if (!AgentExecutionOptions.IsValidDockerDaemonId(executionOptions.DockerExpectedDaemonId))
            failures.Add("AgentExecution:DockerExpectedDaemonId must pin the exact Docker daemon identity in Production Worker");
        if (!executionOptions.HasCanonicalHostExecutablePath("git"))
        {
            failures.Add("AgentExecution:HostExecutablePaths:git must be a canonical absolute path in Production Worker");
        }
        else
        {
            try
            {
                hostExecutableIdentityProvider.ResolveAndVerify("git");
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                failures.Add("the configured Production Worker git executable identity could not be verified");
            }
        }
        if (executionOptions.DockerProbeTimeoutSeconds is < 1 or > 60)
            failures.Add("AgentExecution:DockerProbeTimeoutSeconds must be between 1 and 60");
        if (executionOptions.ContainerUser is "0" or "0:0" || string.IsNullOrWhiteSpace(executionOptions.ContainerUser))
            failures.Add("AgentExecution:ContainerUser must be non-root in Production Worker");
        if (!executionOptions.ReadOnlyRootFileSystem)
            failures.Add("AgentExecution:ReadOnlyRootFileSystem must be enabled in Production Worker");
        if (executionOptions.PullPolicy != "never")
            failures.Add("AgentExecution:PullPolicy must be canonical never in Production Worker");
        if (IsUnsafeNetwork(executionOptions.NetworkMode) || IsUnsafeNetwork(executionOptions.RestoreNetworkMode))
            failures.Add("AgentExecution network mode cannot be host or container:* in Production Worker");
    }

    private static bool IsUnsafeNetwork(string value) =>
        value.Equals("host", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("container:", StringComparison.OrdinalIgnoreCase);

    private sealed record EndpointHealthEvidence(
        OpenAIEndpointDescriptor? Descriptor,
        string? Error);

    private sealed record TransportHealthEvidence(
        OpenAITransportDescriptor? Descriptor,
        string? Error);

}


