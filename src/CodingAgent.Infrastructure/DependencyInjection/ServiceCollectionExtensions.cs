using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Application.Orchestration;
using CodingAgent.Infrastructure.Agents;
using CodingAgent.Infrastructure.Configuration;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Memory;
using CodingAgent.Infrastructure.Projects;
using CodingAgent.Infrastructure.Security;
using CodingAgent.Infrastructure.Tools;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CodingAgent.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCodingAgent(
        this IServiceCollection services,
        IConfiguration configuration,
        bool runsWorker = true,
        bool isProduction = false)
    {
        var agentOptions = configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
        var securityOptions = configuration.GetSection(AgentSecurityOptions.SectionName).Get<AgentSecurityOptions>() ?? new AgentSecurityOptions();
        var openAiOptions = configuration.GetSection(OpenAIOptions.SectionName).Get<OpenAIOptions>() ?? new OpenAIOptions();
        var executionOptions = configuration.GetSection(AgentExecutionOptions.SectionName).Get<AgentExecutionOptions>() ?? new AgentExecutionOptions();
        var commandAuthorizationOptions = configuration
            .GetSection(AgentCommandAuthorizationOptions.SectionName)
            .Get<AgentCommandAuthorizationOptions>() ?? new AgentCommandAuthorizationOptions();
        if (!AgentCommandCapabilityPolicyContract.IsValid(securityOptions))
            throw new InvalidOperationException("AgentSecurity command capability policy is invalid.");
        if (!AgentCommandAuthorizationPolicyContract.IsValid(commandAuthorizationOptions))
            throw new InvalidOperationException("AgentCommandAuthorization exact-verb policy is invalid.");
        var sourceMutationLockOptions = configuration.GetSection(SourceMutationLockOptions.SectionName)
            .Get<SourceMutationLockOptions>() ?? new SourceMutationLockOptions();
        var developerSessionCleanupOptions = configuration.GetSection(DeveloperSessionCleanupOptions.SectionName)
            .Get<DeveloperSessionCleanupOptions>() ?? new DeveloperSessionCleanupOptions();
        var developerReceiptAuthenticationOptions = configuration
            .GetSection(DeveloperReceiptAuthenticationOptions.SectionName)
            .Get<DeveloperReceiptAuthenticationOptions>() ?? new DeveloperReceiptAuthenticationOptions();
        var openAiEndpoint = OpenAIEndpointPolicy.Resolve(openAiOptions.Endpoint);
        var openAiTransport = OpenAITransportPolicy.Resolve(
            openAiOptions.EgressProxyEndpoint,
            openAiOptions.RequireEgressProxy);
        agentOptions.ValidateProductionRanges();
        if (agentOptions.RequireAuthenticatedDeveloperVerificationBeforeFinish &&
            !agentOptions.RequireFreshDeveloperVerificationBeforeFinish)
        {
            throw new InvalidOperationException(
                "Authenticated Developer finish verification requires fresh Developer verification.");
        }
        if (developerReceiptAuthenticationOptions.HasAnySetting() &&
            !developerReceiptAuthenticationOptions.HasCompleteSettings())
        {
            throw new InvalidOperationException(
                "DeveloperReceiptAuthentication configuration is incomplete.");
        }
        if (isProduction && developerReceiptAuthenticationOptions.Enabled &&
            developerReceiptAuthenticationOptions.ExpirationWarningSeconds !=
            DeveloperReceiptAuthenticationOptions.ProductionExpirationWarningSeconds)
        {
            throw new InvalidOperationException(
                "Production DeveloperReceiptAuthentication requires ExpirationWarningSeconds=604800.");
        }
        if (!runsWorker && developerReceiptAuthenticationOptions.Enabled)
            throw new InvalidOperationException(
                "Developer receipt signing material may be configured only on a Worker host.");
        if (runsWorker && isProduction)
        {
            if (!agentOptions.RequireFreshDeveloperVerificationBeforeFinish)
                throw new InvalidOperationException(
                    "Production Worker requires Agent:RequireFreshDeveloperVerificationBeforeFinish=true.");
            if (!agentOptions.RequireAuthenticatedDeveloperVerificationBeforeFinish)
                throw new InvalidOperationException(
                    "Production Worker requires Agent:RequireAuthenticatedDeveloperVerificationBeforeFinish=true.");
            if (!developerReceiptAuthenticationOptions.HasCompleteSettings())
                throw new InvalidOperationException(
                    "Production Worker requires complete DeveloperReceiptAuthentication configuration.");
        }
        openAiOptions.ValidateDurablePayloadLimits();
        openAiOptions.ValidateProductionRanges();
        ValidateDurableTokenBudgetConfiguration(agentOptions, openAiOptions);
        new AgentExecutionOptionsValidator(configuration, runsWorker, isProduction)
            .ValidateForRegistration(executionOptions);
        ValidateExecutionOutputCaptureContract(executionOptions, agentOptions, runsWorker);

        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(agentOptions);
        services.AddSingleton(securityOptions);
        services.AddSingleton(openAiOptions);
        services.AddSingleton(openAiEndpoint);
        services.AddSingleton(openAiTransport);
        services.AddSingleton(executionOptions);
        services.TryAddSingleton(commandAuthorizationOptions);
        services.TryAddSingleton(sourceMutationLockOptions);
        services.TryAddSingleton(developerSessionCleanupOptions);
        services.TryAddSingleton(developerReceiptAuthenticationOptions);
        // Capture the object validated above, never a pre-registered or subsequently replaced
        // mutable options service. All receipt lifecycle consumers share this admitted snapshot.
        services.AddSingleton(new DeveloperReceiptAuthenticationConfigurationSnapshot(
            developerReceiptAuthenticationOptions));

        services.AddSingleton<IAgentKernelFactory, AgentKernelFactory>();
        services.AddSingleton<IAgentChatCompletionProvider, AgentChatCompletionProvider>();
        services.AddSingleton<IAgentExecutionLeaseAccessor, AgentExecutionLeaseAccessor>();
        services.AddSingleton<ILlmOperationStore>(DisabledLlmOperationStore.Instance);
        services.AddSingleton<IDurableOperationStore>(DisabledDurableOperationStore.Instance);
        services.AddSingleton<ILlmDurabilityCheckpoint>(NoopLlmDurabilityCheckpoint.Instance);

        services.AddSingleton<IDeveloperReceiptAuthenticator>(sp =>
        {
            var options = sp.GetRequiredService<DeveloperReceiptAuthenticationConfigurationSnapshot>()
                .CreateOptions();
            if (!options.Enabled)
                return DisabledDeveloperReceiptAuthenticator.Instance;

            var timeProvider = sp.GetRequiredService<TimeProvider>();
            IDeveloperReceiptAuthenticator authenticator = options.Provider switch
            {
                DeveloperReceiptAuthenticationOptions.LocalPemProvider =>
                    EcdsaDeveloperReceiptAuthenticator.Load(options, timeProvider),
                DeveloperReceiptAuthenticationOptions.AzureKeyVaultProvider =>
                    AzureKeyVaultDeveloperReceiptAuthenticator.Load(options, timeProvider),
                _ => throw new InvalidOperationException(
                    "Developer receipt authentication provider is unsupported.")
            };
            return new BoundedDeveloperReceiptAuthenticator(
                authenticator,
                options,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<BoundedDeveloperReceiptAuthenticator>>() ??
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<BoundedDeveloperReceiptAuthenticator>.Instance);
        });

        services.AddHostedService<DeveloperReceiptAuthenticationBoundaryStartupValidator>();
        services.AddHostedService<DeveloperReceiptAuthenticationPossessionStartupValidator>();
        services.AddHostedService<DeveloperReceiptAuthenticationProviderRecoveryService>();

        services.AddSingleton<IOpenAIModelCatalog, OpenAIModelCatalogService>();
        services.AddSingleton<IAgentExecutionBudget, AgentExecutionBudget>();
        services.AddSingleton<IAgentPromptMemoryGate>(
            new AgentPromptMemoryGate(
                AgentOptions.MaximumConcurrentPromptCharacters,
                AgentOptions.MaximumPromptMemoryWaiters,
                TimeSpan.FromSeconds(AgentOptions.PromptMemoryAdmissionTimeoutSeconds)));
        services.AddSingleton<IAgentJsonClient, SemanticKernelJsonClient>();
        services.AddTransient<IPlannerAgent, PlannerAgent>();
        services.AddTransient<IDeveloperAgent, DeveloperAgent>();
        services.AddTransient<IPatchJudgeAgent, PatchJudgeAgent>();
        services.AddTransient<IReviewerAgent, ReviewerAgent>();
        services.AddTransient<IAgentOrchestrator, AgentOrchestrator>();

        services.AddSingleton<IProjectIndexer, ProjectIndexer>();
        services.AddScoped<IProjectMemory, InMemoryProjectMemory>();
        services.AddSingleton<IConversationMemory, InMemoryConversationMemory>();
        services.AddSingleton<IProjectPathValidator, ProjectPathValidator>();
        services.AddSingleton<IProjectLockProvider, ProjectLockProvider>();
        services.AddSingleton<IWorkspaceManager, WorkspaceManager>();

        services.AddSingleton<IFileTool, FileTool>();
        services.AddSingleton<IHostExecutableIdentityProvider, HostExecutableIdentityProvider>();
        services.AddSingleton<IDockerExecutableIdentityProvider, DockerExecutableIdentityProvider>();
        services.AddSingleton<IDockerClientTlsMaterialIdentityProvider, DockerClientTlsMaterialIdentityProvider>();
        services.AddSingleton<IDockerDaemonTlsPeerIdentityProbe>(sp =>
            new DockerDaemonTlsPeerIdentityProbe(
                sp.GetRequiredService<AgentExecutionOptions>(),
                sp.GetRequiredService<IDockerClientTlsMaterialIdentityProvider>(),
                sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICommandExecutionEnvironmentFingerprintProvider>(sp =>
            new CommandExecutionEnvironmentFingerprintProvider(
                sp.GetRequiredService<AgentExecutionOptions>(),
                sp.GetRequiredService<AgentOptions>(),
                sp.GetRequiredService<IHostExecutableIdentityProvider>(),
                sp.GetRequiredService<IDockerExecutableIdentityProvider>(),
                sp.GetRequiredService<IDockerClientTlsMaterialIdentityProvider>()));
        services.AddSingleton(sp => new HostCommandExecutionBackend(
            new ProcessRunner(sp.GetRequiredService<AgentOptions>()),
            sp.GetRequiredService<IHostExecutableIdentityProvider>()));
        services.AddSingleton(sp => new DockerCommandExecutionBackend(
            sp.GetRequiredService<AgentExecutionOptions>(),
            sp.GetRequiredService<AgentOptions>(),
            sp.GetRequiredService<AgentSecurityOptions>(),
            new ProcessRunner(sp.GetRequiredService<AgentOptions>()),
            sp.GetRequiredService<IDockerRuntimeOperationAdmissionGate>(),
            sp.GetRequiredService<IDockerExecutableIdentityProvider>(),
            sp.GetRequiredService<IDockerClientTlsMaterialIdentityProvider>()));
        if (runsWorker && executionOptions.Backend.Equals("Docker", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IDockerDaemonProbe>(sp => new DockerDaemonProbe(
                sp.GetRequiredService<AgentExecutionOptions>(),
                new ProcessRunner(sp.GetRequiredService<AgentOptions>()),
                sp.GetRequiredService<IDockerExecutableIdentityProvider>(),
                sp.GetRequiredService<IDockerClientTlsMaterialIdentityProvider>(),
                sp.GetRequiredService<IDockerDaemonTlsPeerIdentityProbe>()));
            services.AddSingleton<IDockerRuntimeOperationAdmissionGate, DockerDaemonRuntimeOperationAdmissionGate>();
        }
        else
        {
            services.AddSingleton<IDockerRuntimeOperationAdmissionGate>(
                AllowAllDockerRuntimeOperationAdmissionGate.Instance);
        }
        services.AddSingleton<RoutedCommandExecutionBackend>();
        services.AddSingleton<ICommandExecutionBackend>(sp => sp.GetRequiredService<RoutedCommandExecutionBackend>());
        services.AddSingleton<IExecutionSandboxLifecycle>(sp => sp.GetRequiredService<RoutedCommandExecutionBackend>());
        services.AddSingleton<ICommandHardPolicyEvaluator, CommandHardPolicyEvaluator>();
        services.TryAddSingleton<ICommandAuthorizationPolicy>(sp =>
            new ConfiguredCommandAuthorizationPolicy(
                sp.GetRequiredService<AgentCommandAuthorizationOptions>()));
        services.TryAddSingleton<IDurableCommandApprovalResolver>(
            FailClosedDurableCommandApprovalResolver.Instance);
        services.AddSingleton<IShellTool>(sp => new ShellTool(
            sp.GetRequiredService<ICommandExecutionBackend>(),
            sp.GetRequiredService<ICommandHardPolicyEvaluator>()));
        services.AddSingleton<IDurableCommandExecutor>(sp =>
            new DurableCommandExecutor(
                sp.GetRequiredService<IDurableOperationStore>(),
                sp.GetRequiredService<IAgentExecutionLeaseAccessor>(),
                sp.GetRequiredService<ICommandExecutionEnvironmentFingerprintProvider>(),
                sp.GetService<AgentWriterArtifactIdentity>(),
                sp.GetRequiredService<ICommandHardPolicyEvaluator>(),
                sp.GetRequiredService<ICommandAuthorizationPolicy>(),
                sp.GetRequiredService<IDurableCommandApprovalResolver>()));
        services.AddSingleton<IDurableFileMutationExecutor, DurableFileMutationExecutor>();
        services.AddSingleton<IWorkspaceFingerprintProvider, WorkspaceFingerprintProvider>();
        services.AddSingleton<ISourceIntegrationFingerprintProvider, SourceIntegrationFingerprintProvider>();
        services.AddSingleton<LocalDeveloperSessionCheckpointStore>();
        services.AddSingleton<IDeveloperSessionCheckpointStore>(sp =>
            sp.GetRequiredService<LocalDeveloperSessionCheckpointStore>());
        services.AddSingleton<IDeveloperSessionStepStore>(sp =>
            sp.GetRequiredService<LocalDeveloperSessionCheckpointStore>());
        services.AddSingleton<IDeveloperSessionBaselineFingerprintProvider, DeveloperSessionBaselineFingerprintProvider>();
        services.AddSingleton<IDeveloperSessionWorkspaceCleanup, DeveloperSessionWorkspaceCleanup>();
        services.AddSingleton<ISourceIntegrationJournal, LocalSourceIntegrationJournal>();
        services.AddSingleton<SourceIntegrationCoordinator>();
        services.AddSingleton<IDotnetTool, DotnetTool>();
        services.AddSingleton<IGitTool, GitTool>();
        services.AddSingleton<IPatchApplier, PatchApplier>();
        services.AddSingleton<IDeveloperToolExecutor, DeveloperToolExecutor>();
        return services;
    }

    private static void ValidateDurableTokenBudgetConfiguration(
        AgentOptions agentOptions,
        OpenAIOptions openAiOptions)
    {
        if (agentOptions.MaxInputTokensPerRun <= 0 ||
            agentOptions.MaxOutputTokensPerRun <= 0 ||
            agentOptions.MaxTotalTokensPerRun <= 0)
        {
            throw new InvalidOperationException(
                "Agent durable per-run input, output, and total token budgets must all be positive.");
        }

        if (openAiOptions.MaxInputTokensPerCall <= 0 || openAiOptions.MaxOutputTokensPerCall <= 0)
        {
            throw new InvalidOperationException(
                "OpenAI per-call input reservation and output token ceiling must both be positive.");
        }

        long maximumDimensionSum;
        long maximumPerCallTotal;
        try
        {
            maximumDimensionSum = checked(
                agentOptions.MaxInputTokensPerRun + agentOptions.MaxOutputTokensPerRun);
            maximumPerCallTotal = checked(
                (long)openAiOptions.MaxInputTokensPerCall + openAiOptions.MaxOutputTokensPerCall);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(
                "Durable token budget configuration overflows the supported 64-bit accounting range.",
                exception);
        }

        if (agentOptions.MaxTotalTokensPerRun > maximumDimensionSum)
        {
            throw new InvalidOperationException(
                "Agent:MaxTotalTokensPerRun cannot exceed the sum of the per-run input and output ceilings.");
        }

        if (openAiOptions.MaxInputTokensPerCall > agentOptions.MaxInputTokensPerRun ||
            openAiOptions.MaxOutputTokensPerCall > agentOptions.MaxOutputTokensPerRun ||
            maximumPerCallTotal > agentOptions.MaxTotalTokensPerRun)
        {
            throw new InvalidOperationException(
                "OpenAI per-call token reservations must fit within every corresponding durable per-run ceiling.");
        }
    }

    private static void ValidateExecutionOutputCaptureContract(
        AgentExecutionOptions executionOptions,
        AgentOptions agentOptions,
        bool runsWorker)
    {
        if (!runsWorker ||
            !string.Equals(executionOptions.Backend, "Docker", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (agentOptions.MaxCommandOutputLength < CommandCaptureContract.MinimumRetainedCharactersPerStream)
        {
            throw new InvalidOperationException(
                $"Docker execution requires Agent:MaxCommandOutputLength to be at least " +
                $"{CommandCaptureContract.MinimumRetainedCharactersPerStream} characters per stream.");
        }
    }

}





