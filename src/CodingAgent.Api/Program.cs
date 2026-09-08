using System.Threading.RateLimiting;
using CodingAgent.Api.CommandApprovals;
using CodingAgent.Api.CommitRetention;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Coordination;
using CodingAgent.Api.Conversations;
using CodingAgent.Api.Failpoints;
using CodingAgent.Api.Health;
using CodingAgent.Api.Jobs;
using CodingAgent.Api.Journal;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Observability;
using CodingAgent.Api.Security;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Execution;
using CodingAgent.Application.Observability;
using CodingAgent.Infrastructure.Configuration;
using CodingAgent.Infrastructure.DependencyInjection;
using CodingAgent.Infrastructure.Execution;
using CodingAgent.Infrastructure.Integration;
using CodingAgent.Infrastructure.Memory;
using CodingAgent.Infrastructure.Workspaces;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;

// This process-wide parser switch must be set before the host builder can initialize Kestrel.
AgentKestrelAppContextPolicy.Apply();
// ASP.NET Core can otherwise auto-install forwarded-header processing from ambient host
// configuration and clear the default trusted-proxy allowlist. Reject that path before
// builder creation, then reject equivalent appsettings/command-line configuration.
AgentForwardedHeadersStartupPolicy.RejectAmbientEnvironmentEnablement();

var builder = WebApplication.CreateBuilder(args);
AgentForwardedHeadersStartupPolicy.RejectAmbientConfigurationEnablement(builder.Configuration);

// WebApplication's Windows defaults include EventLog, whose ACLs commonly reject low-privilege
// service and container identities. Keep the cross-platform providers so logging cannot replace
// the actual startup-validation exception with an EventLog write failure.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();
builder.Logging.AddEventSourceLogger();
builder.Services.TryAddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton(_ => AgentWriterArtifactIdentityProvider.Shared);
builder.Services.AddSingleton(sp =>
    AgentWriterArtifactCompatibilityPolicyProvider.Load(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<AgentWriterArtifactIdentity>(),
        sp.GetRequiredService<TimeProvider>().GetUtcNow()));
var configuredHostRole = builder.Configuration[$"{AgentHostOptions.SectionName}:Role"];
var hostRole = AgentHostRoleStartupPolicy.Resolve(
    configuredHostRole,
    builder.Environment.IsProduction());
var effectiveHostOptions = new AgentHostOptions { Role = hostRole };
var allowedHostsStartupSnapshot = AgentAllowedHostsStartupPolicy.Capture(
    builder.Configuration,
    builder.Environment.IsProduction());
var sqlServerConnectionStringProductionPolicy = new SqlServerConnectionStringProductionPolicy(
    builder.Configuration,
    hostRole,
    builder.Environment.IsProduction());
var runsApi = effectiveHostOptions.RunsApi;
var runsWorker = effectiveHostOptions.RunsWorker;
var usesDockerExecution = (builder.Configuration[$"{AgentExecutionOptions.SectionName}:Backend"] ?? "Host")
    .Equals("Docker", StringComparison.OrdinalIgnoreCase);
string GetJobStoreProvider() => builder.Configuration["AgentJobs:Provider"] ?? "File";
bool UsesSqlServerJobStore() => GetJobStoreProvider().Equals("SqlServer", StringComparison.OrdinalIgnoreCase);
string GetActionJournalProvider() =>
    builder.Configuration[$"{AgentActionJournalOptions.SectionName}:Provider"] ?? "Disabled";
bool UsesSqlServerActionJournal() =>
    GetActionJournalProvider().Equals("SqlServer", StringComparison.OrdinalIgnoreCase);
var requiresSignedDeploymentRoute = builder.Environment.IsProduction() || UsesSqlServerJobStore();
var configuredManagementListenerOptions = builder.Configuration
    .GetSection(AgentManagementListenerOptions.SectionName)
    .Get<AgentManagementListenerOptions>() ?? new AgentManagementListenerOptions();
var configuredOperatorListenerOptions = builder.Configuration
    .GetSection(AgentOperatorListenerOptions.SectionName)
    .Get<AgentOperatorListenerOptions>() ?? new AgentOperatorListenerOptions();
var usesDedicatedListenerConnectionBudgets =
    configuredManagementListenerOptions.Enabled ||
    (runsApi && configuredOperatorListenerOptions.Enabled);
var configuredHttpTransportOptions =
    builder.Configuration.GetSection(AgentHttpTransportOptions.SectionName).Get<AgentHttpTransportOptions>()
    ?? new AgentHttpTransportOptions();
// Kestrel validates several limits while its options are being configured. Use a complete safe
// snapshot when configuration is malformed so the Options validation below remains the canonical,
// fail-closed startup error instead of a lower-level constructor exception.
var effectiveHttpTransportOptions = configuredHttpTransportOptions.HasValidRanges()
    ? configuredHttpTransportOptions
    : new AgentHttpTransportOptions();

builder.WebHost.UseSockets(options =>
{
    options.Backlog = effectiveHttpTransportOptions.SocketBacklog;
    options.MaxReadBufferSize = effectiveHttpTransportOptions.SocketMaxReadBufferBytes;
    options.MaxWriteBufferSize = effectiveHttpTransportOptions.SocketMaxWriteBufferBytes;
    options.WaitForDataBeforeAllocatingBuffer =
        effectiveHttpTransportOptions.SocketWaitForDataBeforeAllocatingBuffer;
    options.NoDelay = effectiveHttpTransportOptions.SocketNoDelay;
    options.UnsafePreferInlineScheduling =
        effectiveHttpTransportOptions.SocketUnsafePreferInlineScheduling;
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    // Avoid retaining equal materialized request strings across requests in this high-privilege process.
    options.DisableStringReuse = true;
    options.AllowResponseHeaderCompression =
        effectiveHttpTransportOptions.AllowResponseHeaderCompression;
    options.AllowSynchronousIO = effectiveHttpTransportOptions.AllowSynchronousIo;
    options.AllowHostHeaderOverride = effectiveHttpTransportOptions.AllowHostHeaderOverride;
    options.AllowAlternateSchemes = effectiveHttpTransportOptions.AllowAlternateSchemes;
    options.Limits.MaxRequestBodySize = effectiveHttpTransportOptions.MaxRequestBodyBytes;
    options.Limits.MaxRequestBufferSize = effectiveHttpTransportOptions.MaxRequestBufferBytes;
    options.Limits.MaxResponseBufferSize = effectiveHttpTransportOptions.MaxResponseBufferBytes;
    options.Limits.MaxRequestLineSize = effectiveHttpTransportOptions.MaxRequestLineSize;
    options.Limits.MaxRequestHeadersTotalSize = effectiveHttpTransportOptions.MaxRequestHeadersTotalSize;
    options.Limits.MaxRequestHeaderCount = effectiveHttpTransportOptions.MaxRequestHeaderCount;
    options.Limits.Http2.MaxRequestHeaderFieldSize =
        effectiveHttpTransportOptions.Http2MaxRequestHeaderFieldSize;
    options.Limits.RequestHeadersTimeout =
        TimeSpan.FromSeconds(effectiveHttpTransportOptions.RequestHeadersTimeoutSeconds);
    options.Limits.KeepAliveTimeout =
        TimeSpan.FromSeconds(effectiveHttpTransportOptions.KeepAliveTimeoutSeconds);
    options.Limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
        effectiveHttpTransportOptions.MinRequestBodyDataRateBytesPerSecond,
        TimeSpan.FromSeconds(effectiveHttpTransportOptions.MinRequestBodyDataRateGracePeriodSeconds));
    options.Limits.MinResponseDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
        effectiveHttpTransportOptions.MinResponseDataRateBytesPerSecond,
        TimeSpan.FromSeconds(effectiveHttpTransportOptions.MinResponseDataRateGracePeriodSeconds));
    // Kestrel's built-in limit wraps every endpoint pipeline and is therefore process-wide.
    // Dedicated listeners use independent endpoint middleware instead; leaving a shared cap
    // here would let public saturation deny management or operator admission before their
    // reserved budgets execute. Non-dedicated development/test hosts retain the legacy cap.
    options.Limits.MaxConcurrentConnections = usesDedicatedListenerConnectionBudgets
        ? null
        : effectiveHttpTransportOptions.MaxConcurrentConnections;
    options.Limits.MaxConcurrentUpgradedConnections =
        effectiveHttpTransportOptions.MaxConcurrentUpgradedConnections;
    options.Limits.Http2.MaxStreamsPerConnection =
        effectiveHttpTransportOptions.Http2MaxStreamsPerConnection;
    options.Limits.Http2.HeaderTableSize = effectiveHttpTransportOptions.Http2HeaderTableSize;
    options.Limits.Http2.MaxFrameSize = effectiveHttpTransportOptions.Http2MaxFrameSize;
    options.Limits.Http2.KeepAlivePingDelay =
        TimeSpan.FromSeconds(effectiveHttpTransportOptions.Http2KeepAlivePingDelaySeconds);
    options.Limits.Http2.KeepAlivePingTimeout =
        TimeSpan.FromSeconds(effectiveHttpTransportOptions.Http2KeepAlivePingTimeoutSeconds);
    options.Limits.Http2.InitialConnectionWindowSize =
        effectiveHttpTransportOptions.Http2InitialConnectionWindowSize;
    options.Limits.Http2.InitialStreamWindowSize =
        effectiveHttpTransportOptions.Http2InitialStreamWindowSize;
});
builder.Services.Configure<Microsoft.AspNetCore.Builder.IISServerOptions>(options =>
    options.MaxRequestBodySize = effectiveHttpTransportOptions.MaxRequestBodyBytes);
builder.Services.Configure<Microsoft.AspNetCore.Server.HttpSys.HttpSysOptions>(options =>
    options.MaxRequestBodySize = effectiveHttpTransportOptions.MaxRequestBodyBytes);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
    options.MultipartBodyLengthLimit = effectiveHttpTransportOptions.MaxRequestBodyBytes);
builder.Services.AddOptions<AgentHttpTransportOptions>()
    .Bind(builder.Configuration.GetSection(AgentHttpTransportOptions.SectionName))
    .Validate(options => options.HasValidRanges(), AgentHttpTransportOptions.RangeValidationMessage)
    .Validate(options => !builder.Environment.IsProduction() || options.MatchesProductionContract(),
        $"Production requires {AgentHttpTransportOptions.ProductionContractDescription}.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentHttpTransportOptions>>().Value);

builder.Services.AddOptions<AgentHostOptions>()
    .Bind(builder.Configuration.GetSection(AgentHostOptions.SectionName))
    .PostConfigure(options => options.Role = hostRole)
    .Validate(options => options.Role is AgentHostRole.Combined or AgentHostRole.Api or AgentHostRole.Worker,
        "AgentHost:Role must be Combined, Api, or Worker.")
    .Validate(options => !builder.Environment.IsProduction() ||
                         options.Role is AgentHostRole.Api or AgentHostRole.Worker,
        "Production AgentHost:Role must be Api or Worker; Combined is not allowed.")
    .Validate(_ => GetJobStoreProvider().Equals("File", StringComparison.OrdinalIgnoreCase) ||
                   UsesSqlServerJobStore(),
        "AgentJobs:Provider must be File or SqlServer.")
    .Validate(options => options.Role == AgentHostRole.Combined || UsesSqlServerJobStore(),
        "AgentHost roles Api and Worker require AgentJobs:Provider=SqlServer.")
    .Validate(_ => !builder.Environment.IsProduction() || UsesSqlServerJobStore(),
        "Production requires AgentJobs:Provider=SqlServer.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentHostOptions>>().Value);
builder.Services.AddOptions<AgentSecurityOptions>()
    .Bind(builder.Configuration.GetSection(AgentSecurityOptions.SectionName))
    .Validate(AgentCommandCapabilityPolicyContract.IsValid,
        "AgentSecurity command capability policy is invalid.")
    .Validate(options => !runsWorker || !builder.Environment.IsProduction() ||
                         AgentCommandCapabilityPolicyContract.IsProductionWorkerPolicy(options),
        "Production Worker requires the canonical declarative command capability policy: exact dotnet/git verbs, workspace containment, denied dangerous arguments, git-only command environment, and isolated dotnet execution.")
    .ValidateOnStart();
var commandAuthorizationSection =
    builder.Configuration.GetSection(AgentCommandAuthorizationOptions.SectionName);
builder.Services.AddOptions<AgentCommandAuthorizationOptions>()
    .Bind(commandAuthorizationSection)
    .Validate(AgentCommandAuthorizationPolicyContract.IsValid,
        "AgentCommandAuthorization exact-verb policy is invalid.")
    .Validate(_ => !runsWorker || !builder.Environment.IsProduction() || commandAuthorizationSection.Exists(),
        "Production Worker requires an explicit AgentCommandAuthorization section.")
    .Validate(options => !runsWorker || !builder.Environment.IsProduction() ||
                         AgentCommandAuthorizationPolicyContract.IsProductionWorkerPolicy(options),
        "Production Worker command authorization must default deny and classify every canonical dotnet/git verb exactly once as Allow, RequireApproval, or Deny.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentCommandAuthorizationOptions>>().Value);
builder.Services.AddSingleton<ICommandAuthorizationPolicy>(sp =>
    new ConfiguredCommandAuthorizationPolicy(
        sp.GetRequiredService<AgentCommandAuthorizationOptions>()));
builder.Services.AddOptions<AgentDeploymentRouteOptions>()
    .Bind(builder.Configuration.GetSection(AgentDeploymentRouteOptions.SectionName))
    .Validate(options => !options.HasAnySignedAttestationSetting() ||
                         options.HasCompleteSignedAttestationSettings(),
        "AgentDeploymentRoute signed-attestation settings must be complete and canonical.")
    .Validate(options => !options.HasAnySignedAttestationSetting() ||
                         string.IsNullOrWhiteSpace(options.DevelopmentRouteSha256),
        "AgentDeploymentRoute:DevelopmentRouteSha256 cannot be combined with signed attestation settings.")
    .Validate(options => string.IsNullOrWhiteSpace(options.DevelopmentRouteSha256) ||
                         AgentWriterArtifactIdentityProtocol.IsCanonicalSha256(
                             options.DevelopmentRouteSha256),
        "AgentDeploymentRoute:DevelopmentRouteSha256 must be a canonical lowercase SHA-256 digest.")
    .Validate(options => !requiresSignedDeploymentRoute ||
                         options.HasCompleteSignedAttestationSettings(),
        "SQL and Production routing require a complete signed AgentDeploymentRoute attestation.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentDeploymentRouteOptions>>().Value);
builder.Services.AddOptions<AgentConversationOptions>()
    .Bind(builder.Configuration.GetSection(AgentConversationOptions.SectionName))
    .Validate(options => string.Equals(options.Provider, "File", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(options.Provider, "SqlServer", StringComparison.OrdinalIgnoreCase),
        "AgentConversations:Provider must be File or SqlServer.")
    .Validate(options => !builder.Environment.IsProduction() ||
                         string.Equals(options.Provider, "SqlServer", StringComparison.OrdinalIgnoreCase),
        "Production requires AgentConversations:Provider=SqlServer.")
    .Validate(options => !string.Equals(options.Provider, "SqlServer", StringComparison.OrdinalIgnoreCase) ||
                         !string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("CodingAgent")),
        "AgentConversations:Provider=SqlServer requires ConnectionStrings:CodingAgent.")
    .Validate(
        AgentConversationOptions.HasValidPayloadLimits,
        "AgentConversations payload byte limits are invalid or exceed the process safety envelope.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentConversationOptions>>().Value);
builder.Services.AddSingleton(sp => new ConversationPayloadAdmissionGate(
    sp.GetRequiredService<AgentConversationOptions>().MaxInFlightPayloadMemoryBytes,
    sp.GetRequiredService<AgentConversationOptions>().MaxQueuedPayloadOperations,
    sp.GetRequiredService<AgentConversationOptions>().MaxPayloadQueueWaitMilliseconds,
    sp.GetRequiredService<TimeProvider>()));


builder.Services.AddOptions<AgentActionJournalOptions>()
    .Bind(builder.Configuration.GetSection(AgentActionJournalOptions.SectionName))
    .Validate(options => string.Equals(options.Provider, "Disabled", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(options.Provider, "SqlServer", StringComparison.OrdinalIgnoreCase),
        "AgentJournal:Provider must be Disabled or SqlServer.")
    .Validate(options => !builder.Environment.IsProduction() || options.UsesSqlServer,
        "Production requires AgentJournal:Provider=SqlServer.")
    .Validate(options => !options.UsesSqlServer ||
                         !string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("CodingAgent")),
        "AgentJournal:Provider=SqlServer requires ConnectionStrings:CodingAgent.")
    .Validate(_ => !UsesSqlServerJobStore() || UsesSqlServerActionJournal(),
        "AgentJobs:Provider=SqlServer requires AgentJournal:Provider=SqlServer.")
    .Validate(_ => !UsesSqlServerActionJournal() || UsesSqlServerJobStore(),
        "AgentJournal:Provider=SqlServer requires AgentJobs:Provider=SqlServer.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentActionJournalOptions>>().Value);
builder.Services.AddOptions<DeveloperSessionCleanupOptions>()
    .Bind(builder.Configuration.GetSection(DeveloperSessionCleanupOptions.SectionName))
    .Validate(options => options.ImmediateDeleteAttempts is >= 1 and <= 10,
        "DeveloperSessionCleanup:ImmediateDeleteAttempts must be between 1 and 10.")
    .Validate(options => options.ImmediateRetryDelayMilliseconds is >= 0 and <= 5_000,
        "DeveloperSessionCleanup:ImmediateRetryDelayMilliseconds must be between 0 and 5000.")
    .Validate(options => options.ReaperPollIntervalSeconds is >= 1 and <= 3_600,
        "DeveloperSessionCleanup:ReaperPollIntervalSeconds must be between 1 and 3600.")
    .Validate(options => options.ReaperBatchSize is >= 1 and <= 1_000,
        "DeveloperSessionCleanup:ReaperBatchSize must be between 1 and 1000.")
    .Validate(options => options.MaxReaperAttempts is >= 1 and <= 1_000,
        "DeveloperSessionCleanup:MaxReaperAttempts must be between 1 and 1000.")
    .Validate(options => options.MaxOrphanAgeHours is >= 1 and <= 8_760,
        "DeveloperSessionCleanup:MaxOrphanAgeHours must be between 1 and 8760.")
    .Validate(options => options.RetryBaseDelaySeconds is >= 1 and <= 3_600,
        "DeveloperSessionCleanup:RetryBaseDelaySeconds must be between 1 and 3600.")
    .Validate(options => options.RetryMaxDelaySeconds >= options.RetryBaseDelaySeconds &&
                         options.RetryMaxDelaySeconds <= 86_400,
        "DeveloperSessionCleanup:RetryMaxDelaySeconds must be between RetryBaseDelaySeconds and 86400.")
    .Validate(options => options.ProcessingClaimTimeoutSeconds is >= 10 and <= 86_400,
        "DeveloperSessionCleanup:ProcessingClaimTimeoutSeconds must be between 10 and 86400.")
    .Validate(options => options.HealthMaxPendingRecords is >= 0 and <= 1_000_000,
        "DeveloperSessionCleanup:HealthMaxPendingRecords must be between 0 and 1000000.")
    .Validate(options => !runsWorker || !builder.Environment.IsProduction() || options.Enabled,
        "Production Worker requires DeveloperSessionCleanup:Enabled=true.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DeveloperSessionCleanupOptions>>().Value);

if (runsApi)
{
    builder.Services.AddControllers(options =>
    {
        options.Filters.Add<CorrelationIdProblemDetailsResultFilter>();
    }).AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
}

builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
        context.ProblemDetails.Extensions["correlationId"] =
            CorrelationIdMiddleware.GetCorrelationId(context.HttpContext);
});
builder.Services.AddAgentFailpoints(builder.Environment);
builder.Services.AddAgentObservability(builder.Configuration, builder.Environment);
builder.Services.AddOptions<AgentReadinessOptions>()
    .Bind(builder.Configuration.GetSection(AgentReadinessOptions.SectionName))
    .Validate(options => options.HardDeadlineSeconds is >= 6 and <= 60,
        "AgentReadiness:HardDeadlineSeconds must be between 6 and 60.")
    .Validate(options => options.MaximumConcurrentWaiters is >= 1 and <= 1024,
        "AgentReadiness:MaximumConcurrentWaiters must be between 1 and 1024.")
    .Validate(options => !builder.Environment.IsProduction() ||
                         options.HardDeadlineSeconds == AgentReadinessOptions.ProductionHardDeadlineSeconds,
        "Production requires AgentReadiness:HardDeadlineSeconds=6.")
    .Validate(options => !builder.Environment.IsProduction() ||
                         options.MaximumConcurrentWaiters == AgentReadinessOptions.ProductionMaximumConcurrentWaiters,
        "Production requires AgentReadiness:MaximumConcurrentWaiters=64.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentReadinessOptions>>().Value);
var healthChecks = builder.Services.AddHealthChecks()
    .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<AgentConfigurationHealthCheck>("configuration", tags: ["ready"])
    .AddCheck<AgentJobStoreHealthCheck>("job-store", tags: ["ready"])
    .AddCheck<AgentConversationStoreHealthCheck>("conversation-store", tags: ["ready"])
    .AddCheck<AgentActionJournalHealthCheck>("action-journal", tags: ["ready"])
    .AddCheck<AgentOtlpTlsMaterialHealthCheck>("otlp-tls-material", tags: ["ready"]);
if (runsApi)
    healthChecks.AddCheck<AgentSubmissionAdmissionHealthCheck>("submission-admission", tags: ["ready"]);
if (runsWorker)
{
    builder.Services.AddSingleton<DeveloperReceiptAuthenticationCapabilityEvaluator>();
    healthChecks.AddCheck<DeploymentRouteHealthCheck>("deployment-route", tags: ["ready"]);
    healthChecks.AddCheck<WorkerExecutionAdmissionHealthCheck>(
        "worker-execution-admission",
        tags: ["ready"]);
    healthChecks.AddCheck<DeveloperSessionCleanupHealthCheck>("developer-session-cleanup", tags: ["ready"]);
    healthChecks.AddCheck<DeveloperReceiptAuthenticationHealthCheck>(
        "developer-receipt-authentication",
        tags: ["ready"]);
    if (usesDockerExecution)
        healthChecks.AddCheck<DockerDaemonHealthCheck>("docker-daemon", tags: ["ready"]);
}
builder.Services.AddSingleton<IAgentReadinessCheckRunner, AgentReadinessHealthCheckRunner>();
builder.Services.AddSingleton<AgentReadinessCoordinator>();
var configuredAgentApiOptions =
    builder.Configuration.GetSection(AgentApiOptions.SectionName).Get<AgentApiOptions>() ?? new AgentApiOptions();
builder.Services.AddOptions<AgentApiOptions>()
    .Bind(builder.Configuration.GetSection(AgentApiOptions.SectionName))
    .Validate(options => HttpHeaderNameValidator.IsValid(options.ApiKeyHeaderName),
        "AgentApi:ApiKeyHeaderName must be a valid HTTP header name.")
    .Validate(options => options.HasUnambiguousApiKeyHeaderName(),
        "AgentApi:ApiKeyHeaderName must not be Authorization.")
    .Validate(options => options.GlobalPermitLimit is >= 1 and <= 1_000_000, "AgentApi:GlobalPermitLimit must be between 1 and 1000000.")
    .Validate(options => options.JobSubmissionPermitLimit is >= 1 and <= 100_000, "AgentApi:JobSubmissionPermitLimit must be between 1 and 100000.")
    .Validate(options => options.RateLimitWindowSeconds is >= 1 and <= 3600, "AgentApi:RateLimitWindowSeconds must be between 1 and 3600.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() || options.RequireApiKey,
        "Production API requires AgentApi:RequireApiKey=true.")
    .Validate(options => !runsApi || !options.RequireApiKey ||
                         options.HasValidConfiguredCredentials(allowLegacy: !builder.Environment.IsProduction()),
        $"AgentApi requires unique valid credentials with single-value API keys between {AgentApiOptions.MinimumApiKeyUtf8Bytes} and {AgentApiOptions.MaximumApiKeyUtf8Bytes} UTF-8 bytes.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() || options.HasValidScopedCredentials(),
        "Production API requires complete scoped AgentApi:Credentials and rejects legacy AgentApi:ApiKey/ApiKeys.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() || !options.EnableSynchronousRuns, "Synchronous agent runs must be disabled in Production.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() || options.RequireIdempotencyKeyForMutations,
        "Production API requires AgentApi:RequireIdempotencyKeyForMutations=true.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentApiOptions>>().Value);
builder.Services.AddSingleton<ApiKeyCredentialResolver>();
var configuredCommandApprovalOperatorOptions = builder.Configuration
    .GetSection(AgentCommandApprovalOperatorOptions.SectionName)
    .Get<AgentCommandApprovalOperatorOptions>() ?? new AgentCommandApprovalOperatorOptions();
builder.Services.AddOptions<AgentCommandApprovalOperatorOptions>()
    .Bind(builder.Configuration.GetSection(AgentCommandApprovalOperatorOptions.SectionName))
    .Validate(options => HttpHeaderNameValidator.IsValid(options.ApiKeyHeaderName),
        "AgentCommandApprovalOperator:ApiKeyHeaderName must be a valid HTTP header name.")
    .Validate(options => HttpHeaderNameValidator.IsValid(options.TicketHeaderName),
        "AgentCommandApprovalOperator:TicketHeaderName must be a valid HTTP header name.")
    .Validate(options => options.HasUnambiguousHeaderNames(configuredAgentApiOptions.ApiKeyHeaderName),
        "Command-approval operator, ticket, Agent API, Authorization, and Idempotency-Key headers must be distinct.")
    .Validate(options => options.PermitLimit is >= 1 and <= 100_000,
        "AgentCommandApprovalOperator:PermitLimit must be between 1 and 100000.")
    .Validate(options => options.RateLimitWindowSeconds is >= 1 and <= 3_600,
        "AgentCommandApprovalOperator:RateLimitWindowSeconds must be between 1 and 3600.")
    .Validate(options => options.MaximumPageSize is >= 1 and <= 100,
        "AgentCommandApprovalOperator:MaximumPageSize must be between 1 and 100.")
    .Validate(options => options.StartupTimeoutSeconds is >= 1 and <= 120,
        "AgentCommandApprovalOperator:StartupTimeoutSeconds must be between 1 and 120.")
    .Validate(options => options.QueryTimeoutSeconds is >= 1 and <= 30,
        "AgentCommandApprovalOperator:QueryTimeoutSeconds must be between 1 and 30.")
    .Validate(options => options.DecisionTimeoutSeconds is >= 1 and <= 60,
        "AgentCommandApprovalOperator:DecisionTimeoutSeconds must be between 1 and 60.")
    .Validate(options => options.DecisionTimeoutSeconds >= options.QueryTimeoutSeconds,
        "AgentCommandApprovalOperator:DecisionTimeoutSeconds must be at least QueryTimeoutSeconds.")
    .Validate(options => Enum.IsDefined(options.CredentialRevocationMode),
        "AgentCommandApprovalOperator:CredentialRevocationMode must be ConfigurationOnly or SqlServer.")
    .Validate(options => options.CredentialExpiryWarningSeconds is >=
                             AgentCommandApprovalOperatorOptions.MinimumCredentialExpiryWarningSeconds and <=
                             AgentCommandApprovalOperatorOptions.MaximumCredentialExpiryWarningSeconds,
        $"AgentCommandApprovalOperator:CredentialExpiryWarningSeconds must be between {AgentCommandApprovalOperatorOptions.MinimumCredentialExpiryWarningSeconds} and {AgentCommandApprovalOperatorOptions.MaximumCredentialExpiryWarningSeconds}.")
    .Validate(options => !runsApi || !options.Enabled || options.HasValidScopedCredentials(),
        $"Enabled command-approval operator API requires 1-{AgentCommandApprovalOperatorOptions.MaximumCredentialCount} unique scoped Credentials with a unique canonical lowercase CredentialIdSha256, single-value API keys between {AgentCommandApprovalOperatorOptions.MinimumApiKeyUtf8Bytes} and {AgentCommandApprovalOperatorOptions.MaximumApiKeyUtf8Bytes} UTF-8 bytes, a canonical ActorSha256, an explicit Reader/Denier/Approver role, one canonical lowercase ProjectScopeSha256, a UTC validity window between {AgentCommandApprovalOperatorOptions.MinimumCredentialLifetimeSeconds} and {AgentCommandApprovalOperatorOptions.MaximumCredentialLifetimeSeconds} seconds, and an optional canonical UTC RevokedAtUtc inside that window; one actor may hold multiple role/scope authorization bindings, and legacy ApiKey/ApiKeys settings are rejected.")
    .Validate(options => !runsApi || !options.Enabled || options.HasContinuousApproverCoverage(
            TimeProvider.System.GetUtcNow(),
            TimeSpan.FromSeconds(options.CredentialExpiryWarningSeconds)),
        "Enabled command-approval operator API requires continuous active Approver credential coverage for every configured project scope through CredentialExpiryWarningSeconds.")
    .Validate(options => !runsApi || !options.Enabled || options.UsesDistinctCredentials(configuredAgentApiOptions),
        "Command-approval operator API keys must not reuse Agent API credentials.")
    .Validate(options => !runsApi || !options.Enabled ||
                         !string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("CodingAgentCommandApprovalOperator")),
        "Enabled command-approval operator API requires ConnectionStrings:CodingAgentCommandApprovalOperator.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() ||
                         !configuredAgentApiOptions.RequireHumanApproval || options.Enabled,
        "Production API with AgentApi:RequireHumanApproval=true requires AgentCommandApprovalOperator:Enabled=true.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() || !options.Enabled ||
                         options.CredentialRevocationMode ==
                         CommandApprovalOperatorCredentialRevocationMode.SqlServer,
        "Production command-approval operator API requires AgentCommandApprovalOperator:CredentialRevocationMode=SqlServer.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentCommandApprovalOperatorOptions>>().Value);
builder.Services.AddOptions<AgentManagementListenerOptions>()
    .Bind(builder.Configuration.GetSection(AgentManagementListenerOptions.SectionName))
    .Validate(options => !options.Enabled || options.HasValidEndpointContract(),
        "Enabled AgentManagementListener requires distinct valid PublicPort and Port values.")
    .Validate(options => !options.Enabled || options.IsCompatibleWith(configuredOperatorListenerOptions),
        "AgentManagementListener must share the operator public port and use a distinct management port.")
    .Validate(options => !builder.Environment.IsProduction() || options.MatchesProductionContract(),
        "Production requires the dedicated AgentManagementListener on public port 8080 and management port 8081.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentManagementListenerOptions>>().Value);
builder.Services.AddOptions<AgentOperatorListenerOptions>()
    .Bind(builder.Configuration.GetSection(AgentOperatorListenerOptions.SectionName))
    .Validate(options => !options.Enabled || options.HasValidEndpointContract(),
        "Enabled AgentOperatorListener requires distinct valid PublicPort and Port values.")
    .Validate(options => !options.Enabled || options.HasCompleteTlsConfiguration(),
        "Enabled AgentOperatorListener requires absolute stable TLS material and generation paths, a canonical lowercase DNS SAN name, a bounded TLS handshake deadline, and a bounded rotation policy.")
    .Validate(options => options.Enabled || options.HasNoResidualTlsConfiguration(),
        "Disabled AgentOperatorListener rejects residual certificate, private-key, CA, and DNS-name configuration.")
    .Validate(options => !options.Enabled || configuredCommandApprovalOperatorOptions.Enabled,
        "AgentOperatorListener cannot be enabled while AgentCommandApprovalOperator is disabled.")
    .Validate(options => !options.Enabled || !configuredManagementListenerOptions.Enabled ||
                         configuredManagementListenerOptions.IsCompatibleWith(options),
        "AgentOperatorListener must share the management public port and use a distinct operator port.")
    .Validate(options => !runsApi || !builder.Environment.IsProduction() ||
                         !configuredCommandApprovalOperatorOptions.Enabled || options.MatchesProductionContract(),
        "Production command-approval operator API requires the dedicated AgentOperatorListener on public port 8080 and mTLS port 8443 with the reviewed Service DNS SAN and five-second TLS handshake deadline.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentOperatorListenerOptions>>().Value);
builder.Services.AddSingleton<AgentOperatorTlsRotationMetrics>();
builder.Services.AddSingleton<AgentListenerConnectionAdmission>();
builder.Services.AddSingleton<AgentOperatorTlsMaterialProvider>();
builder.Services.AddSingleton<
    Microsoft.Extensions.Options.IConfigureOptions<
        Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>,
    AgentOperatorKestrelOptionsSetup>();
if (runsApi)
{
    builder.Services.AddHostedService<AgentOperatorListenerStartupValidator>();
    builder.Services.AddHostedService<AgentOperatorTlsMaterialReloadService>();
}
builder.Services.AddSingleton<ICommandApprovalOperatorCredentialRevocationSource>(sp =>
{
    var options = sp.GetRequiredService<AgentCommandApprovalOperatorOptions>();
    return options.CredentialRevocationMode switch
    {
        CommandApprovalOperatorCredentialRevocationMode.ConfigurationOnly =>
            new ConfigurationOnlyCommandApprovalOperatorCredentialRevocationSource(
                sp.GetRequiredService<TimeProvider>()),
        CommandApprovalOperatorCredentialRevocationMode.SqlServer =>
            new SqlServerCommandApprovalOperatorCredentialRevocationSource(
                sp.GetRequiredService<IConfiguration>()
                    .GetConnectionString("CodingAgentCommandApprovalOperator")
                ?? throw new InvalidOperationException(
                    "ConnectionStrings:CodingAgentCommandApprovalOperator is required for central credential revocation."),
                options),
        _ => throw new InvalidOperationException(
            "AgentCommandApprovalOperator:CredentialRevocationMode is invalid.")
    };
});
builder.Services.AddSingleton(sp => new CommandApprovalOperatorCredentialResolver(
    sp.GetRequiredService<AgentCommandApprovalOperatorOptions>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ICommandApprovalOperatorCredentialRevocationSource>()));
if (runsApi)
{
    healthChecks.AddCheck<CommandApprovalOperatorCredentialHealthCheck>(
        "command-approval-operator-credentials",
        tags: ["ready"]);
    healthChecks.AddCheck<AgentOperatorTlsMaterialHealthCheck>(
        "operator-tls-material",
        tags: ["ready"]);
}
builder.Services.AddOptions<AgentCommandApprovalExpiryOptions>()
    .Bind(builder.Configuration.GetSection(AgentCommandApprovalExpiryOptions.SectionName))
    .Validate(options => options.PollIntervalSeconds is >= 1 and <= 3_600,
        "AgentCommandApprovalExpiry:PollIntervalSeconds must be between 1 and 3600.")
    .Validate(options => options.BatchSize is >= 1 and <= 5_000,
        "AgentCommandApprovalExpiry:BatchSize must be between 1 and 5000.")
    .Validate(options => options.QueryPageSize is >= 1 and <= AgentCommandApprovalExpiryOptions.SqlMaximumPageSize,
        "AgentCommandApprovalExpiry:QueryPageSize must be between 1 and 500.")
    .Validate(options => options.QueryPageSize <= options.BatchSize,
        "AgentCommandApprovalExpiry:QueryPageSize must not exceed BatchSize.")
    .Validate(options => options.CommandTimeoutSeconds is >= 1 and <= 60,
        "AgentCommandApprovalExpiry:CommandTimeoutSeconds must be between 1 and 60.")
    .Validate(options => !runsWorker || !builder.Environment.IsProduction() ||
                         !configuredAgentApiOptions.RequireHumanApproval || options.Enabled,
        "Production Worker with AgentApi:RequireHumanApproval=true requires AgentCommandApprovalExpiry:Enabled=true.")
    .Validate(options => !options.Enabled || !runsWorker || !UsesSqlServerActionJournal() ||
                         !string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("CodingAgent")),
        "Enabled command-approval expiry reaper requires ConnectionStrings:CodingAgent.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentCommandApprovalExpiryOptions>>().Value);
builder.Services.AddOptions<AgentCommitRetentionOptions>()
    .Bind(builder.Configuration.GetSection(AgentCommitRetentionOptions.SectionName))
    .Validate(options => options.RetentionHours is >= 1 and <= 87_600,
        "AgentCommitRetention:RetentionHours must be between 1 and 87600.")
    .Validate(options => options.PollIntervalSeconds is >= 1 and <= 3_600,
        "AgentCommitRetention:PollIntervalSeconds must be between 1 and 3600.")
    .Validate(options => options.BatchSize is >= 1 and <= 5_000,
        "AgentCommitRetention:BatchSize must be between 1 and 5000.")
    .Validate(options => options.QueryPageSize is >= 1 and <= AgentCommitRetentionOptions.SqlMaximumPageSize,
        "AgentCommitRetention:QueryPageSize must be between 1 and 500.")
    .Validate(options => options.QueryPageSize <= options.BatchSize,
        "AgentCommitRetention:QueryPageSize must not exceed BatchSize.")
    .Validate(options => options.RetryBaseDelaySeconds is >= 1 and <= 3_600,
        "AgentCommitRetention:RetryBaseDelaySeconds must be between 1 and 3600.")
    .Validate(options => options.RetryMaxDelaySeconds >= options.RetryBaseDelaySeconds &&
                         options.RetryMaxDelaySeconds <= 86_400,
        "AgentCommitRetention:RetryMaxDelaySeconds must be between RetryBaseDelaySeconds and 86400.")
    .Validate(options => options.MaxAttempts is >= 1 and <= 1_000,
        "AgentCommitRetention:MaxAttempts must be between 1 and 1000.")
    .Validate(options => options.DispatchRecoveryDelaySeconds is >= 1 and <= 86_400,
        "AgentCommitRetention:DispatchRecoveryDelaySeconds must be between 1 and 86400.")
    .Validate(options => options.CommandTimeoutSeconds is >= 1 and <= 300,
        "AgentCommitRetention:CommandTimeoutSeconds must be between 1 and 300.")
    .Validate(options => options.DispatchRecoveryDelaySeconds > options.CommandTimeoutSeconds,
        "AgentCommitRetention:DispatchRecoveryDelaySeconds must exceed CommandTimeoutSeconds.")
    .Validate(options => options.HealthMaxReadyRecords is >= 0 and <= 1_000_000,
        "AgentCommitRetention:HealthMaxReadyRecords must be between 0 and 1000000.")
    .Validate(options => !builder.Environment.IsProduction() || options.Enabled,
        "Production hosts require AgentCommitRetention:Enabled=true so CommitOnly intents cannot omit the durable retention contract.")
    .Validate(options => !options.Enabled || !runsWorker ||
                         (UsesSqlServerJobStore() && UsesSqlServerActionJournal()),
        "Enabled AgentCommitRetention requires AgentJobs=SqlServer and AgentJournal=SqlServer on Worker hosts.")
    .Validate(options => !options.Enabled || !runsWorker ||
                         !string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("CodingAgent")),
        "Enabled AgentCommitRetention requires ConnectionStrings:CodingAgent.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentCommitRetentionOptions>>().Value);
if (runsApi)
{
    builder.Services.AddSingleton<ICommandApprovalOperatorStore>(sp =>
        new SqlServerCommandApprovalOperatorStore(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgentCommandApprovalOperator")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgentCommandApprovalOperator is required for the command-approval operator store."),
            sp.GetRequiredService<AgentCommandApprovalOperatorOptions>()));
    builder.Services.AddHostedService(sp => new CommandApprovalOperatorStartupValidator(
        sp.GetRequiredService<AgentCommandApprovalOperatorOptions>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<CommandApprovalOperatorCredentialResolver>()));
}
var submissionAdmissionOptionsValidator = new AgentSubmissionAdmissionOptionsValidator(
    builder.Configuration,
    runsApi,
    builder.Environment.IsProduction());
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<AgentSubmissionAdmissionOptions>>(
    submissionAdmissionOptionsValidator);
builder.Services.AddOptions<AgentSubmissionAdmissionOptions>()
    .Bind(builder.Configuration.GetSection(AgentSubmissionAdmissionOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentSubmissionAdmissionOptions>>().Value);
builder.Services.AddSingleton<IAgentSubmissionAdmissionStateSource>(sp =>
    sp.GetRequiredService<AgentSubmissionAdmissionOptions>().Provider switch
    {
        AgentSubmissionAdmissionProvider.Configuration =>
            ActivatorUtilities.CreateInstance<ConfigurationAgentSubmissionAdmissionStateSource>(sp),
        AgentSubmissionAdmissionProvider.SqlServer =>
            ActivatorUtilities.CreateInstance<SqlServerAgentSubmissionAdmissionStateSource>(sp),
        _ => throw new InvalidOperationException("Unsupported submission admission provider.")
    });
builder.Services.AddSingleton<IAgentSubmissionAdmissionGate, AgentSubmissionAdmissionGate>();
if (runsApi)
    builder.Services.AddHostedService<AgentSubmissionAdmissionStartupValidator>();
var agentExecutionOptionsValidator = new AgentExecutionOptionsValidator(
    builder.Configuration,
    runsWorker,
    builder.Environment.IsProduction());
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<AgentExecutionOptions>>(
    agentExecutionOptionsValidator);
builder.Services.AddOptions<AgentExecutionOptions>()
    .Bind(builder.Configuration.GetSection(AgentExecutionOptions.SectionName))
    .ValidateOnStart();
// Validate before any root-provider allocation. ValidateOnStart remains registered as a second
// enforcement point for the standard options pipeline and future host composition changes.
agentExecutionOptionsValidator.ValidateConfiguration();
var sourceMutationLockOptionsValidator = new SourceMutationLockOptionsValidator(
    builder.Configuration,
    runsApi,
    runsWorker,
    builder.Environment.IsProduction());
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<SourceMutationLockOptions>>(
    sourceMutationLockOptionsValidator);
builder.Services.AddOptions<SourceMutationLockOptions>()
    .Bind(builder.Configuration.GetSection(SourceMutationLockOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<SourceMutationLockOptions>>().Value);
builder.Services.AddSingleton<SourceIdentityBindingVerifier>();
builder.Services.AddOptions<AgentJobOptions>()
    .Bind(builder.Configuration.GetSection(AgentJobOptions.SectionName))
    .Validate(options => options.MaxConcurrentJobs is >= 1 and <= 64, "AgentJobs:MaxConcurrentJobs must be between 1 and 64.")
    .Validate(options => options.MaxQueueDepth is >= 1 and <= 100_000, "AgentJobs:MaxQueueDepth must be between 1 and 100000.")
    .Validate(options => options.MaxAttemptsPerLineage is >= 1 and <= 100, "AgentJobs:MaxAttemptsPerLineage must be between 1 and 100.")
    .Validate(options => options.MaxEventsPerJob is >= 100 and <= 100_000, "AgentJobs:MaxEventsPerJob must be between 100 and 100000.")
    .Validate(options => options.EventReadBatchSize is >= 1 and <= 5_000, "AgentJobs:EventReadBatchSize must be between 1 and 5000.")
    .Validate(options => options.MaxConcurrentEventStreams is >= 1 and <= 4_096, "AgentJobs:MaxConcurrentEventStreams must be between 1 and 4096.")
    .Validate(options => options.EventStreamRetryAfterSeconds is >= 1 and <= 60, "AgentJobs:EventStreamRetryAfterSeconds must be between 1 and 60.")
    .Validate(options => options.LeaseDurationSeconds is >= 15 and <= 3600, "AgentJobs:LeaseDurationSeconds must be between 15 and 3600.")
    .Validate(options => options.LeaseHeartbeatSeconds >= 1 && options.LeaseHeartbeatSeconds * 2 < options.LeaseDurationSeconds, "AgentJobs:LeaseHeartbeatSeconds must be less than half of LeaseDurationSeconds.")
    .Validate(options => options.CommandApprovalTtlSeconds is >= 1 and <= 604_800, "AgentJobs:CommandApprovalTtlSeconds must be between 1 and 604800.")
    .Validate(options => options.DurablePollIntervalMilliseconds is >= 50 and <= 30_000, "AgentJobs:DurablePollIntervalMilliseconds must be between 50 and 30000.")
    .Validate(options => options.DurablePollMaxBackoffSeconds is >= 1 and <= 600, "AgentJobs:DurablePollMaxBackoffSeconds must be between 1 and 600.")
    .Validate(options => options.DurablePollMaxBackoffSeconds * 1000L >= options.DurablePollIntervalMilliseconds, "AgentJobs:DurablePollMaxBackoffSeconds must not be shorter than DurablePollIntervalMilliseconds.")
    .Validate(options => double.IsFinite(options.DurablePollJitterRatio) && options.DurablePollJitterRatio is >= 0 and <= 0.5, "AgentJobs:DurablePollJitterRatio must be between 0 and 0.5.")
    .Validate(options => options.DeveloperReceiptSigningRecoveryInitialBackoffSeconds is >= 30 and <= 3600, "AgentJobs:DeveloperReceiptSigningRecoveryInitialBackoffSeconds must be between 30 and 3600.")
    .Validate(options => options.DeveloperReceiptSigningRecoveryMaxBackoffSeconds is >= 1 and <= 86_400, "AgentJobs:DeveloperReceiptSigningRecoveryMaxBackoffSeconds must be between 1 and 86400.")
    .Validate(options => options.DeveloperReceiptSigningRecoveryMaxBackoffSeconds >= options.DeveloperReceiptSigningRecoveryInitialBackoffSeconds, "AgentJobs:DeveloperReceiptSigningRecoveryMaxBackoffSeconds must not be shorter than DeveloperReceiptSigningRecoveryInitialBackoffSeconds.")
    .Validate(options => options.DeveloperReceiptSigningRecoveryMaxAttempts is >= 0 and <= 100, "AgentJobs:DeveloperReceiptSigningRecoveryMaxAttempts must be between 0 and 100.")
    .Validate(options => double.IsFinite(options.DeveloperReceiptSigningRecoveryJitterRatio) && options.DeveloperReceiptSigningRecoveryJitterRatio is >= 0 and <= 0.5, "AgentJobs:DeveloperReceiptSigningRecoveryJitterRatio must be between 0 and 0.5.")
    .Validate(options => options.SourceLeaseRecoveryInitialBackoffSeconds is >= 1 and <= 3600, "AgentJobs:SourceLeaseRecoveryInitialBackoffSeconds must be between 1 and 3600.")
    .Validate(options => options.SourceLeaseRecoveryMaxBackoffSeconds is >= 1 and <= 86_400, "AgentJobs:SourceLeaseRecoveryMaxBackoffSeconds must be between 1 and 86400.")
    .Validate(options => options.SourceLeaseRecoveryMaxBackoffSeconds >= options.SourceLeaseRecoveryInitialBackoffSeconds, "AgentJobs:SourceLeaseRecoveryMaxBackoffSeconds must not be shorter than SourceLeaseRecoveryInitialBackoffSeconds.")
    .Validate(options => options.SourceLeaseRecoveryMaxAttempts is >= 0 and <= 100, "AgentJobs:SourceLeaseRecoveryMaxAttempts must be between 0 and 100.")
    .Validate(options => double.IsFinite(options.SourceLeaseRecoveryJitterRatio) && options.SourceLeaseRecoveryJitterRatio is >= 0 and <= 0.5, "AgentJobs:SourceLeaseRecoveryJitterRatio must be between 0 and 0.5.")
    .Validate(options => double.IsFinite(options.WorkerAdmissionRetryJitterRatio) && options.WorkerAdmissionRetryJitterRatio is >= 0 and <= 0.5, "AgentJobs:WorkerAdmissionRetryJitterRatio must be between 0 and 0.5.")
    .Validate(options => options.WorkerAdmissionCheckTimeoutSeconds is >= 1 and <= 60, "AgentJobs:WorkerAdmissionCheckTimeoutSeconds must be between 1 and 60.")
    .Validate(options => double.IsFinite(options.WorkerAdmissionRefreshJitterRatio) && options.WorkerAdmissionRefreshJitterRatio is >= 0 and <= 0.5, "AgentJobs:WorkerAdmissionRefreshJitterRatio must be between 0 and 0.5.")
    .Validate(options => options.ShutdownDrainSeconds is >= 1 and <= 3600, "AgentJobs:ShutdownDrainSeconds must be between 1 and 3600.")
    .Validate(options => options.ShutdownFinalizationReserveSeconds is >= 1 and <= 600, "AgentJobs:ShutdownFinalizationReserveSeconds must be between 1 and 600.")
    .Validate(options => !string.IsNullOrWhiteSpace(options.WorkerId) && options.WorkerId.Length <= 100, "AgentJobs:WorkerId is required and must be at most 100 characters.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentJobOptions>>().Value);
builder.Services.AddOptions<Microsoft.Extensions.Hosting.HostOptions>()
    .Configure<AgentJobOptions, AgentObservabilityOptions>((hostOptions, jobOptions, observabilityOptions) =>
    {
        var telemetryFlushMilliseconds = observabilityOptions.Enabled
            ? observabilityOptions.ShutdownFlushTimeoutMilliseconds
            : 0;
        var workerShutdownMilliseconds = runsWorker
            ? checked((jobOptions.ShutdownDrainSeconds + jobOptions.ShutdownFinalizationReserveSeconds) * 1_000L)
            : 0;
        var minimumShutdownTimeout = TimeSpan.FromMilliseconds(checked(
            workerShutdownMilliseconds + telemetryFlushMilliseconds));
        if (hostOptions.ShutdownTimeout < minimumShutdownTimeout)
            hostOptions.ShutdownTimeout = minimumShutdownTimeout;
    });

if (runsApi)
{
    builder.Services.AddRateLimiter(options =>
    {
        var api = builder.Configuration.GetSection(AgentApiOptions.SectionName).Get<AgentApiOptions>() ?? new AgentApiOptions();
        var commandApprovalOperator = builder.Configuration
            .GetSection(AgentCommandApprovalOperatorOptions.SectionName)
            .Get<AgentCommandApprovalOperatorOptions>() ?? new AgentCommandApprovalOperatorOptions();
        var jobs = builder.Configuration
            .GetSection(AgentJobOptions.SectionName)
            .Get<AgentJobOptions>() ?? new AgentJobOptions();
        var maxConcurrentEventStreams = jobs.MaxConcurrentEventStreams is >= 1 and <= 4_096
            ? jobs.MaxConcurrentEventStreams
            : new AgentJobOptions().MaxConcurrentEventStreams;
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            var isOperatorRoute = context.Request.Path.StartsWithSegments("/api/operator");
            var partitionKey = isOperatorRoute
                ? context.RequestServices
                    .GetRequiredService<CommandApprovalOperatorCredentialResolver>()
                    .GetRateLimitPartitionKey(context)
                : context.RequestServices
                    .GetRequiredService<ApiKeyCredentialResolver>()
                    .GetRateLimitPartitionKey(context);
            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey,
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = isOperatorRoute
                        ? commandApprovalOperator.PermitLimit
                        : api.GlobalPermitLimit,
                    Window = TimeSpan.FromSeconds(isOperatorRoute
                        ? commandApprovalOperator.RateLimitWindowSeconds
                        : api.RateLimitWindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });
        options.AddPolicy("job-submission", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.RequestServices
                    .GetRequiredService<ApiKeyCredentialResolver>()
                    .GetRateLimitPartitionKey(context),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = api.JobSubmissionPermitLimit,
                    Window = TimeSpan.FromSeconds(api.RateLimitWindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
        options.AddConcurrencyLimiter(
            AgentJobOptions.EventStreamRateLimitPolicyName,
            limiter =>
            {
                limiter.PermitLimit = maxConcurrentEventStreams;
                limiter.QueueLimit = 0;
                limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
            });
        options.OnRejected = async (context, cancellationToken) =>
        {
            var endpointPolicy = context.HttpContext.GetEndpoint()?
                .Metadata.GetMetadata<EnableRateLimitingAttribute>()?
                .PolicyName;
            var hasLimiterRetryAfter = context.Lease.TryGetMetadata(
                MetadataName.RetryAfter,
                out TimeSpan _);
            var eventStreamConcurrencyRejected =
                string.Equals(
                    endpointPolicy,
                    AgentJobOptions.EventStreamRateLimitPolicyName,
                    StringComparison.Ordinal) &&
                !hasLimiterRetryAfter;

            if (eventStreamConcurrencyRejected)
                _ = AgentDiagnostics.TryRecordJobEventStreamRejected();

            var configuredRetryAfterSeconds = context.HttpContext.Request.Path.StartsWithSegments("/api/operator")
                ? commandApprovalOperator.RateLimitWindowSeconds
                : api.RateLimitWindowSeconds;
            var retryAfterSeconds = eventStreamConcurrencyRejected
                ? jobs.EventStreamRetryAfterSeconds
                : configuredRetryAfterSeconds;
            context.HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await context.HttpContext.Response.WriteAsJsonAsync(new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Title = eventStreamConcurrencyRejected
                    ? "Job event stream capacity exhausted"
                    : "Request rate limit exceeded",
                Status = StatusCodes.Status429TooManyRequests,
                Extensions = { ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context.HttpContext) }
            }, cancellationToken);
        };
    });
}

builder.Services.AddCodingAgent(builder.Configuration, runsWorker, builder.Environment.IsProduction());
builder.Services.Replace(ServiceDescriptor.Singleton<AgentSecurityOptions>(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentSecurityOptions>>().Value));
builder.Services.Replace(ServiceDescriptor.Singleton<AgentExecutionOptions>(sp =>
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentExecutionOptions>>().Value));
builder.Services.AddSingleton(sp => AgentDeploymentRouteAdmissionProvider.Load(
    sp.GetRequiredService<AgentDeploymentRouteOptions>(),
    requiresSignedDeploymentRoute,
    validateWorkerTarget: runsWorker,
    sp.GetRequiredService<AgentWriterArtifactIdentity>(),
    sp.GetRequiredService<ICommandExecutionEnvironmentFingerprintProvider>(),
    sp.GetRequiredService<TimeProvider>().GetUtcNow()));
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<AgentDeploymentRouteAdmissionContext>().DeploymentRoute);
builder.Services.AddHostedService<AgentDeploymentRouteStartupValidator>();
if (runsWorker)
{
    builder.Services.AddSingleton(sp => new WorkerAdmissionRefreshDelay(
        sp.GetRequiredService<AgentJobOptions>().WorkerAdmissionRefreshJitterRatio));
    builder.Services.AddSingleton<DeploymentRouteWorkerExecutionAdmissionGate>();
    builder.Services.AddSingleton<DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate>();
    if (usesDockerExecution)
        builder.Services.AddSingleton<DockerWorkerExecutionAdmissionGate>();
}
builder.Services.AddSingleton<IWorkerExecutionAdmissionGate>(sp =>
{
    if (!runsWorker)
        return DisabledWorkerExecutionAdmissionGate.Instance;

    var gates = new List<IWorkerExecutionAdmissionGate>
    {
        sp.GetRequiredService<DeploymentRouteWorkerExecutionAdmissionGate>(),
        sp.GetRequiredService<DeveloperReceiptAuthenticationWorkerExecutionAdmissionGate>()
    };
    if (usesDockerExecution)
        gates.Add(sp.GetRequiredService<DockerWorkerExecutionAdmissionGate>());
    return new BoundedWorkerExecutionAdmissionGate(
        new CompositeWorkerExecutionAdmissionGate(gates.ToArray()),
        TimeSpan.FromSeconds(sp.GetRequiredService<AgentJobOptions>().WorkerAdmissionCheckTimeoutSeconds),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<BoundedWorkerExecutionAdmissionGate>>());
});
builder.Services.AddSingleton<ILlmDurabilityCheckpoint, AgentFailpointLlmDurabilityCheckpoint>();

if (UsesSqlServerActionJournal())
{
    builder.Services.AddSingleton<IActionJournalRepository>(sp =>
        new SqlServerActionJournalRepository(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException("ConnectionStrings:CodingAgent is required for the action journal."),
            sp.GetRequiredService<AgentWriterArtifactIdentity>(),
            sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>(),
            sp.GetRequiredService<TimeProvider>(),
            validateRuntimePermissions: true));
    builder.Services.AddSingleton<SqlServerLlmOperationStore>(sp =>
        new SqlServerLlmOperationStore(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException("ConnectionStrings:CodingAgent is required for the durable LLM operation store.")));
    builder.Services.Replace(ServiceDescriptor.Singleton<ILlmOperationStore>(sp =>
        sp.GetRequiredService<SqlServerLlmOperationStore>()));
    builder.Services.AddSingleton<ILlmRunFinalizationStore>(sp =>
        sp.GetRequiredService<SqlServerLlmOperationStore>());
    builder.Services.AddSingleton<SqlServerDeveloperSessionCheckpointStore>(sp =>
        new SqlServerDeveloperSessionCheckpointStore(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for the durable Developer session checkpoint store.")));
    builder.Services.AddSingleton<IDeveloperSessionRunFinalizationStore>(sp =>
        sp.GetRequiredService<SqlServerDeveloperSessionCheckpointStore>());
    builder.Services.Replace(ServiceDescriptor.Singleton<IDurableOperationStore>(sp =>
        new SqlServerDurableOperationStore(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException("ConnectionStrings:CodingAgent is required for the durable command operation store."),
            sp.GetRequiredService<AgentWriterArtifactIdentity>(),
            sp.GetRequiredService<AgentWriterArtifactCompatibilityPolicy>(),
            sp.GetRequiredService<TimeProvider>())));
    builder.Services.Replace(ServiceDescriptor.Singleton<IDurableCommandApprovalResolver>(sp =>
        new SqlServerDurableCommandApprovalResolver(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException("ConnectionStrings:CodingAgent is required for the durable command approval resolver."))));
    builder.Services.AddSingleton(sp =>
        new SqlServerProjectLockProvider(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for cross-process source mutation locking."),
            sp.GetRequiredService<IGitTool>(),
            sp.GetRequiredService<SourceMutationLockOptions>()));
    builder.Services.Replace(ServiceDescriptor.Singleton<IProjectLockProvider>(sp =>
        sp.GetRequiredService<SqlServerProjectLockProvider>()));
}
builder.Services.Replace(ServiceDescriptor.Singleton<ISourceIntegrationJournal>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var configuredJobStore = configuration["AgentJobs:Provider"] ?? "File";
    var configuredJournal =
        configuration[$"{AgentActionJournalOptions.SectionName}:Provider"] ?? "Disabled";
    if (configuredJobStore.Equals("SqlServer", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
    {
        return new SqlServerSourceIntegrationJournal(
            configuration.GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for the durable source integration journal."));
    }
    if (configuredJobStore.Equals("File", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        return new LocalSourceIntegrationJournal();

    throw new InvalidOperationException(
        "Source integration journal configuration must be AgentJobs=SqlServer with AgentJournal=SqlServer " +
        "or AgentJobs=File with AgentJournal=Disabled.");
}));

builder.Services.Replace(ServiceDescriptor.Singleton<IWorkspaceCheckpointStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var configuredJobStore = configuration["AgentJobs:Provider"] ?? "File";
    var configuredJournal =
        configuration[$"{AgentActionJournalOptions.SectionName}:Provider"] ?? "Disabled";
    if (configuredJobStore.Equals("SqlServer", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
        return new SqlServerWorkspaceCheckpointStore(
            configuration.GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for the durable workspace checkpoint store."));
    if (configuredJobStore.Equals("File", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        return new LocalWorkspaceCheckpointStore();
    return DisabledWorkspaceCheckpointStore.Instance;
}));
builder.Services.Replace(ServiceDescriptor.Singleton<IDeveloperSessionCheckpointStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var configuredJobStore = configuration["AgentJobs:Provider"] ?? "File";
    var configuredJournal =
        configuration[$"{AgentActionJournalOptions.SectionName}:Provider"] ?? "Disabled";
    if (configuredJobStore.Equals("SqlServer", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
        return sp.GetRequiredService<SqlServerDeveloperSessionCheckpointStore>();
    if (configuredJobStore.Equals("File", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        return sp.GetRequiredService<LocalDeveloperSessionCheckpointStore>();

    throw new InvalidOperationException(
        "Developer session checkpoint configuration must be AgentJobs=SqlServer with AgentJournal=SqlServer " +
        "or AgentJobs=File with AgentJournal=Disabled.");
}));
builder.Services.Replace(ServiceDescriptor.Singleton<IDeveloperSessionStepStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var configuredJobStore = configuration["AgentJobs:Provider"] ?? "File";
    var configuredJournal =
        configuration[$"{AgentActionJournalOptions.SectionName}:Provider"] ?? "Disabled";
    if (configuredJobStore.Equals("SqlServer", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
        return new SqlServerDeveloperSessionStepStore(
            configuration.GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for the durable Developer session step store."));
    if (configuredJobStore.Equals("File", StringComparison.OrdinalIgnoreCase) &&
        configuredJournal.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        return sp.GetRequiredService<LocalDeveloperSessionCheckpointStore>();

    throw new InvalidOperationException(
        "Developer session step-store configuration must be AgentJobs=SqlServer with AgentJournal=SqlServer " +
        "or AgentJobs=File with AgentJournal=Disabled.");
}));
builder.Services.AddHostedService<ActionJournalStartupValidator>();
if (UsesSqlServerActionJournal() && runsWorker)
{
    builder.Services.AddHostedService<SqlServerProjectLockStartupValidator>();
    builder.Services.AddSingleton<ICommandApprovalExpiryStore>(sp =>
        new SqlServerCommandApprovalExpiryStore(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for the command-approval expiry store."),
            sp.GetRequiredService<AgentCommandApprovalExpiryOptions>()));
    builder.Services.AddSingleton<IRetainedGitReferenceStore>(sp =>
        new SqlServerRetainedGitReferenceStore(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("CodingAgent")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:CodingAgent is required for the retained Git reference store."),
            sp.GetRequiredService<AgentCommitRetentionOptions>()));
    builder.Services.AddHostedService<SqlServerCommitRetentionStartupValidator>();
    builder.Services.AddHostedService<CommandApprovalExpiryReaper>();
    builder.Services.AddHostedService<RetainedGitReferenceReaper>();
    healthChecks.AddCheck<CommitRetentionHealthCheck>("commit-retention", tags: ["ready"]);
}
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<AgentConversationOptions>();
    var environment = sp.GetRequiredService<IWebHostEnvironment>();
    var storagePath = options.StoragePath is { Length: > 0 } configured
        ? Path.GetFullPath(configured)
        : Path.Combine(environment.ContentRootPath, "App_Data", "conversations");
    return new FileConversationMemory(storagePath, sp.GetRequiredService<ILogger<FileConversationMemory>>());
});
builder.Services.AddSingleton<SqlServerConversationMemory>();
builder.Services.AddSingleton<IConversationMemory>(sp =>
{
    var provider = sp.GetRequiredService<AgentConversationOptions>().Provider;
    return string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase)
        ? sp.GetRequiredService<SqlServerConversationMemory>()
        : string.Equals(provider, "File", StringComparison.OrdinalIgnoreCase)
            ? sp.GetRequiredService<FileConversationMemory>()
            : throw new InvalidOperationException($"不支持的 AgentConversations:Provider: {provider}");
});
builder.Services.AddHostedService<ConversationStoreStartupValidator>();
builder.Services.AddSingleton(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var environment = sp.GetRequiredService<IWebHostEnvironment>();
    var storagePath = configuration["AgentJobs:StoragePath"] is { Length: > 0 } configured
        ? Path.GetFullPath(configured)
        : Path.Combine(environment.ContentRootPath, "App_Data", "jobs");
    return new FileAgentJobStore(storagePath, sp.GetRequiredService<ILogger<FileAgentJobStore>>());
});
builder.Services.AddSingleton<IAgentJobStore>(sp =>
{
    var provider = sp.GetRequiredService<IConfiguration>()["AgentJobs:Provider"] ?? "File";
    return string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase)
        ? ActivatorUtilities.CreateInstance<SqlServerAgentJobStore>(sp)
        : string.Equals(provider, "File", StringComparison.OrdinalIgnoreCase)
            ? sp.GetRequiredService<FileAgentJobStore>()
            : throw new InvalidOperationException($"不支持的 AgentJobs:Provider: {provider}");
});
builder.Services.AddSingleton<AgentJobManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentJobManager>());
if (runsWorker)
    builder.Services.AddHostedService<DeveloperSessionCleanupReaper>();

// Reject these control-plane safety contracts before constructing the production service provider.
// Minimal-host test observers can otherwise race host teardown and replace the configuration
// failure with ObjectDisposedException, while production would also allocate resources needlessly.
submissionAdmissionOptionsValidator.ValidateConfiguration();
sourceMutationLockOptionsValidator.ValidateConfiguration();
sqlServerConnectionStringProductionPolicy.ValidateConfiguration();
AgentAllowedHostsStartupPolicy.Apply(builder.Services, allowedHostsStartupSnapshot);
var app = builder.Build();
app.UseExceptionHandler();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ResponseSecurityHeadersMiddleware>();
app.UseMiddleware<AgentOperatorListenerIsolationMiddleware>();

if (runsApi)
{
    app.UseRateLimiter();
    app.UseMiddleware<CommandApprovalOperatorAuthenticationMiddleware>();
    app.UseMiddleware<ApiKeyAuthenticationMiddleware>();
}

app.UseMiddleware<RequestBodyLimitMiddleware>();

if (runsApi)
{
    // 提供同源的多 Agent 可视化控制台，避免额外前端部署和跨域配置。
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.MapHealthChecks("/health/live", HealthResponseWriter.ForTag("live"))
    .DisableRateLimiting();
app.MapAgentReadiness("/health/ready")
    .DisableRateLimiting();
app.MapAgentReadiness("/health")
    .DisableRateLimiting();

if (runsApi)
{
    app.MapControllers();
    app.MapFallback("/api", ApiEndpointNotFound);
    app.MapFallback("/api/{**path}", ApiEndpointNotFound);
    app.MapFallback("/health/{**path}", HealthEndpointNotFound);
    app.MapFallbackToFile("index.html");
}

app.Run();

static IResult ApiEndpointNotFound(HttpContext context) =>
    ControlPlaneEndpointNotFound(context, "API endpoint not found");

static IResult HealthEndpointNotFound(HttpContext context) =>
    ControlPlaneEndpointNotFound(context, "Health endpoint not found");

static IResult ControlPlaneEndpointNotFound(HttpContext context, string title) => Results.Problem(
    title: title,
    statusCode: StatusCodes.Status404NotFound,
    extensions: new Dictionary<string, object?>
    {
        ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(context)
    });

public partial class Program;
