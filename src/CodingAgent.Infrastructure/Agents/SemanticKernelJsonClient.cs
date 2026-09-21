using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Utilities;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace CodingAgent.Infrastructure.Agents;

/// <summary>
/// Semantic Kernel JSON client. Explicit logical operations use the durable LLM journal whenever a
/// fenced job execution lease is installed; legacy callers keep the existing retry behavior.
/// </summary>
public sealed class SemanticKernelJsonClient : IAgentJsonClient
{
    private const string ActionType = "llm/json-completion";
    private const string HandlerVersion = "semantic-kernel-json/v10";
    private const string StructuredOutputUnsupportedCode = "structured_output_unsupported";
    private const string JsonValidationRejectedCode = "json_validation_rejected";
    private const string RequestBodyTooLargeCode = "request_body_too_large";
    private const string RequestBufferUnavailableCode = "request_buffer_unavailable";
    private const string ResponseBufferUnavailableCode = "response_buffer_unavailable";
    private const string RawResponseTooLargeCode = "raw_response_too_large";
    private const string RawResponseMalformedUtf16Code = "raw_response_malformed_utf16";
    private const string CanonicalResponseTooLargeCode = "canonical_response_too_large";
    private const string ProviderTokenUsageMissingCode = "provider_token_usage_missing";
    private const string ProviderTokenUsageInvalidCode = "provider_token_usage_invalid";
    private const string ProviderTokenUsageExceedsReservationCode = "provider_token_usage_exceeds_reservation";
    private const string CodexAutoReviewModelId = "codex-auto-review";
    private const double DefaultTemperature = 0.1;
    private const string DefaultTemperatureIdentity = "0.1";
    private const string OmittedTemperatureIdentity = "omitted";
    private static readonly TimeSpan DefaultProviderCancellationGrace = TimeSpan.FromSeconds(1);

    private enum ProviderRequestMode
    {
        Durable,
        Legacy
    }

    private enum ProviderAbandonmentReason
    {
        HardDeadline,
        CallerCancelled
    }

    private readonly IAgentChatCompletionProvider _chatCompletionProvider;
    private readonly bool _apiKeyConfigured;
    private readonly OpenAIModelRoutingSnapshot _routingSnapshot;
    private readonly CompletionLimits _completionLimits;
    private readonly int _maxOperationDispatches;
    private readonly OpenAIEndpointDescriptor _endpoint;
    private readonly OpenAITransportDescriptor _transport;
    private readonly IAgentExecutionBudget _executionBudget;
    private readonly ILlmOperationStore _operationStore;
    private readonly IAgentExecutionLeaseAccessor _leaseAccessor;
    private readonly ILlmDurabilityCheckpoint _durabilityCheckpoint;
    private readonly ILogger<SemanticKernelJsonClient> _logger;
    private readonly SemaphoreSlim _llmConcurrency;
    private readonly TimeSpan _providerRequestTimeout;
    private readonly TimeSpan _providerCancellationGrace;
    private readonly object _operationGatesSync = new();
    private readonly Dictionary<Guid, OperationGate> _operationGates = [];
    private int _structuredOutputUnsupported;

    private static readonly JsonDocumentOptions StrictDocumentOptions = new()
    {
        AllowDuplicateProperties = false,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64
    };
    private static readonly JsonSerializerOptions StrictJsonOptions = CreateJsonOptions();
    private static readonly JsonSerializerOptions StructuredOutputSchemaJsonOptions =
        CreateStructuredOutputSchemaJsonOptions();
    private static readonly ConcurrentDictionary<Type, StructuredOutputContract> StructuredOutputContracts = new();
    private static readonly AIJsonSchemaCreateOptions StrictSchemaOptions = new()
    {
        TransformOptions = new AIJsonSchemaTransformOptions
        {
            DisallowAdditionalProperties = true,
            RequireAllProperties = true
        }
    };

    private sealed record StructuredOutputContract(JsonElement Schema, bool UsesEnvelope);
    private sealed record StructuredOutputEnvelope<T>(T Result);

    private sealed record CompletionLimits(
        int JsonRetryCount,
        int MaxResponseCharacters,
        int MaxInputTokensPerCall,
        int MaxOutputTokensPerCall,
        int RetryBaseDelayMilliseconds,
        int RetryMaxDelaySeconds)
    {
        public static CompletionLimits Capture(OpenAIOptions options)
        {
            // Validate the captured values, not a caller-owned object that can change later.
            var captured = new OpenAIOptions
            {
                JsonRetryCount = options.JsonRetryCount,
                MaxResponseCharacters = options.MaxResponseCharacters,
                MaxInputTokensPerCall = options.MaxInputTokensPerCall,
                MaxOutputTokensPerCall = options.MaxOutputTokensPerCall,
                RetryBaseDelayMilliseconds = options.RetryBaseDelayMilliseconds,
                RetryMaxDelaySeconds = options.RetryMaxDelaySeconds
            };
            captured.ValidateDurablePayloadLimits();
            captured.ValidateProductionRanges();
            return new CompletionLimits(
                captured.JsonRetryCount,
                captured.MaxResponseCharacters,
                captured.MaxInputTokensPerCall,
                captured.MaxOutputTokensPerCall,
                captured.RetryBaseDelayMilliseconds,
                captured.RetryMaxDelaySeconds);
        }
    }

    public SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILogger<SemanticKernelJsonClient> logger)
        : this(
            chatCompletionProvider,
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            agentOptions,
            executionBudget,
            DisabledLlmOperationStore.Instance,
            new AgentExecutionLeaseAccessor(),
            NoopLlmDurabilityCheckpoint.Instance,
            logger)
    {
    }

    public SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILogger<SemanticKernelJsonClient> logger)
        : this(
            chatCompletionProvider,
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            agentOptions,
            executionBudget,
            operationStore,
            leaseAccessor,
            NoopLlmDurabilityCheckpoint.Instance,
            logger)
    {
    }

    public SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILlmDurabilityCheckpoint durabilityCheckpoint,
        ILogger<SemanticKernelJsonClient> logger)
        : this(
            chatCompletionProvider,
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            agentOptions,
            executionBudget,
            operationStore,
            leaseAccessor,
            durabilityCheckpoint,
            logger)
    {
    }

    public SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILlmDurabilityCheckpoint durabilityCheckpoint,
        ILogger<SemanticKernelJsonClient> logger)
        : this(
            chatCompletionProvider,
            options,
            endpoint,
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            agentOptions,
            executionBudget,
            operationStore,
            leaseAccessor,
            durabilityCheckpoint,
            logger)
    {
    }

    public SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        OpenAITransportDescriptor transport,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILlmDurabilityCheckpoint durabilityCheckpoint,
        ILogger<SemanticKernelJsonClient> logger)
        : this(
            chatCompletionProvider,
            options,
            endpoint,
            transport,
            agentOptions,
            executionBudget,
            operationStore,
            leaseAccessor,
            durabilityCheckpoint,
            logger,
            GetProviderRequestTimeout(options),
            DefaultProviderCancellationGrace)
    {
    }

    internal SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILlmDurabilityCheckpoint durabilityCheckpoint,
        ILogger<SemanticKernelJsonClient> logger,
        TimeSpan providerRequestTimeout,
        TimeSpan providerCancellationGrace)
        : this(
            chatCompletionProvider,
            options,
            OpenAIEndpointPolicy.Resolve(options.Endpoint),
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            agentOptions,
            executionBudget,
            operationStore,
            leaseAccessor,
            durabilityCheckpoint,
            logger,
            providerRequestTimeout,
            providerCancellationGrace)
    {
    }

    internal SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILlmDurabilityCheckpoint durabilityCheckpoint,
        ILogger<SemanticKernelJsonClient> logger,
        TimeSpan providerRequestTimeout,
        TimeSpan providerCancellationGrace)
        : this(
            chatCompletionProvider,
            options,
            endpoint,
            OpenAITransportPolicy.Resolve(options.EgressProxyEndpoint, options.RequireEgressProxy),
            agentOptions,
            executionBudget,
            operationStore,
            leaseAccessor,
            durabilityCheckpoint,
            logger,
            providerRequestTimeout,
            providerCancellationGrace)
    {
    }

    internal SemanticKernelJsonClient(
        IAgentChatCompletionProvider chatCompletionProvider,
        OpenAIOptions options,
        OpenAIEndpointDescriptor endpoint,
        OpenAITransportDescriptor transport,
        AgentOptions agentOptions,
        IAgentExecutionBudget executionBudget,
        ILlmOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ILlmDurabilityCheckpoint durabilityCheckpoint,
        ILogger<SemanticKernelJsonClient> logger,
        TimeSpan providerRequestTimeout,
        TimeSpan providerCancellationGrace)
    {
        ArgumentNullException.ThrowIfNull(chatCompletionProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(agentOptions);
        ArgumentNullException.ThrowIfNull(executionBudget);
        ArgumentNullException.ThrowIfNull(operationStore);
        ArgumentNullException.ThrowIfNull(leaseAccessor);
        ArgumentNullException.ThrowIfNull(durabilityCheckpoint);
        ArgumentNullException.ThrowIfNull(logger);
        var routingSnapshot = OpenAIModelRoutingSnapshot.Capture(options);
        // Admit process policy before dependency identity getters can execute caller code.
        var completionLimits = CompletionLimits.Capture(options);
        var maxConcurrentLlmCalls = Math.Max(1, agentOptions.MaxConcurrentLlmCalls);
        var apiKeyConfigured = !string.IsNullOrWhiteSpace(options.ApiKey);
        options.ValidateDurablePayloadLimits();
        options.ValidateProductionRanges();
        EnsurePositive(providerRequestTimeout, nameof(providerRequestTimeout));
        EnsurePositive(providerCancellationGrace, nameof(providerCancellationGrace));
        if (!string.Equals(
                chatCompletionProvider.EndpointFingerprint,
                endpoint.EndpointFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The chat completion provider endpoint identity does not match the frozen process endpoint identity.");
        }
        if (!string.Equals(
                chatCompletionProvider.TransportFingerprint,
                transport.TransportFingerprint,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The chat completion provider transport identity does not match the frozen process transport identity.");
        }

        if (chatCompletionProvider is IOpenAIModelRoutingSnapshotSource source &&
            !routingSnapshot.Matches(source.RoutingSnapshot))
        {
            throw new InvalidOperationException(
                "The chat completion provider routing policy does not match the frozen client routing policy.");
        }

        _chatCompletionProvider = chatCompletionProvider;
        _apiKeyConfigured = apiKeyConfigured;
        _routingSnapshot = routingSnapshot;
        _completionLimits = completionLimits;
        _maxOperationDispatches = checked(_completionLimits.JsonRetryCount + 1);
        _endpoint = endpoint;
        _transport = transport;
        _executionBudget = executionBudget;
        _operationStore = operationStore;
        _leaseAccessor = leaseAccessor;
        _durabilityCheckpoint = durabilityCheckpoint;
        _logger = logger;
        _llmConcurrency = new SemaphoreSlim(maxConcurrentLlmCalls);
        _providerRequestTimeout = providerRequestTimeout;
        _providerCancellationGrace = providerCancellationGrace;
    }

    public Task<T> CompleteAsync<T>(string systemPrompt, string userPrompt, CancellationToken cancellationToken) =>
        CompleteLegacyAsync<T>(AgentModelPurpose.General, systemPrompt, userPrompt, cancellationToken);

    public Task<T> CompleteAsync<T>(AgentModelPurpose purpose, string systemPrompt, string userPrompt,
        CancellationToken cancellationToken) =>
        CompleteLegacyAsync<T>(purpose, systemPrompt, userPrompt, cancellationToken);

    public Task<T> CompleteAsync<T>(LlmOperationContext operation, AgentModelPurpose purpose,
        string systemPrompt, string userPrompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var lease = _leaseAccessor.Current;
        return lease is not null && _operationStore.IsDurable
            ? CompleteDurableAsync<T>(operation, lease, purpose, systemPrompt, userPrompt, cancellationToken)
            : CompleteLegacyAsync<T>(purpose, systemPrompt, userPrompt, cancellationToken);
    }

    private async Task<T> CompleteDurableAsync<T>(
        LlmOperationContext operation,
        AgentJournalExecutionLease lease,
        AgentModelPurpose purpose,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken)
    {
        ValidateLeaseIdentity(lease);
        ValidateOperationContext(operation);

        var normalizedSystemPrompt = NormalizePrompt(systemPrompt);
        var normalizedUserPrompt = NormalizePrompt(userPrompt);
        var responseType = typeof(T).FullName ?? typeof(T).Name;
        var systemPromptHash = ComputeHash(normalizedSystemPrompt);
        var userPromptHash = ComputeHash(normalizedUserPrompt);

        LlmOperationDefinition BuildDefinition(
            string routeModelId,
            string routeFingerprint,
            bool structuredOutput)
        {
            var inputEnvelope = new OperationInputEnvelope(
                ActionType,
                HandlerVersion,
                new
                {
                    operation.PromptTemplateId,
                    operation.PromptTemplateVersion,
                    Purpose = purpose.ToString(),
                    ResponseType = responseType,
                    SystemPrompt = normalizedSystemPrompt,
                    UserPrompt = normalizedUserPrompt
                },
                new
                {
                    ModelId = routeModelId,
                    RouteFingerprint = routeFingerprint,
                    EndpointFingerprint = _endpoint.EndpointFingerprint,
                    TransportFingerprint = _transport.TransportFingerprint,
                    StructuredOutput = structuredOutput,
                    Temperature = GetTemperatureIdentity(routeModelId)
                },
                new
                {
                    operation.ResponseContractId,
                    operation.ResponseContractVersion,
                    operation.ParserVersion,
                    operation.ValidatorVersion,
                    _completionLimits.MaxResponseCharacters,
                    MaxOperationDispatches = _maxOperationDispatches,
                    lease.MaxLlmInputTokens,
                    lease.MaxLlmOutputTokens,
                    lease.MaxLlmTotalTokens,
                    _completionLimits.MaxInputTokensPerCall,
                    _completionLimits.MaxOutputTokensPerCall,
                    MaxTotalTokensPerCall = checked(
                        (long)_completionLimits.MaxInputTokensPerCall + _completionLimits.MaxOutputTokensPerCall)
                });
            var input = OperationIdentity.ComputeInputFingerprint(inputEnvelope);
            var operationId = OperationIdentity.CreateOperationId(
                lease.RunAttemptId, operation.NodeKey, operation.ActionKey, ActionType, input.InputHash);
            return new LlmOperationDefinition(
                operationId,
                operation.NodeKey,
                operation.ActionKey,
                input.InputHash,
                ActionType,
                HandlerVersion,
                operation.ResponseContractId,
                operation.ResponseContractVersion,
                operation.ParserVersion,
                operation.ValidatorVersion,
                routeModelId,
                routeFingerprint,
                structuredOutput,
                systemPromptHash,
                userPromptHash);
        }

        // Serialize by logical action, not by input-derived OperationId. This prevents concurrent
        // prompt/route drift from creating separate in-process dispatch streams.
        var logicalGateId = OperationIdentity.CreateOperationId(
            lease.RunAttemptId,
            operation.NodeKey,
            operation.ActionKey,
            "llm/logical-operation-gate",
            new string('0', 64));
        using var operationGate = await AcquireOperationGateAsync(logicalGateId, cancellationToken);

        // Recovery must consult the frozen logical operation before model discovery. Verified and
        // RawObserved results therefore remain usable when the catalog/provider is unavailable.
        var persisted = await _operationStore.GetByLogicalKeyAsync(
            lease, operation.NodeKey, operation.ActionKey, cancellationToken);

        LlmOperationDefinition definition;
        if (persisted is not null)
        {
            definition = BuildDefinition(
                persisted.RouteModelId,
                persisted.RouteFingerprint,
                persisted.StructuredOutput);
        }
        else
        {
            EnsureConfigured();
            var routingRequest = new AgentModelRequest(
                purpose,
                normalizedSystemPrompt.Length + normalizedUserPrompt.Length,
                responseType);
            var selectedRoute = await _chatCompletionProvider.GetAsync(
                routingRequest, Array.Empty<string>(), cancellationToken);
            var routeFingerprint = ComputeCanonicalHash(new
            {
                Version = "llm-route/v1",
                Purpose = purpose.ToString(),
                ResponseType = responseType,
                selectedRoute.ModelId,
                selectedRoute.SelectionReason,
                _routingSnapshot.AutoSelectModel,
                _routingSnapshot.AutonomousModelRouting,
                _routingSnapshot.MinimumAutonomousModelVersion,
                PreferredPlanningModels = _routingSnapshot.PreferredPlanningModels.ToArray(),
                PreferredCodingModels = _routingSnapshot.PreferredCodingModels.ToArray(),
                PreferredReviewModels = _routingSnapshot.PreferredReviewModels.ToArray(),
                AdditionalAutonomousModels = _routingSnapshot.AdditionalAutonomousModels.ToArray()
            });
            definition = BuildDefinition(selectedRoute.ModelId, routeFingerprint, structuredOutput: true);
        }

        var operationId = definition.OperationId;
        var snapshot = await _operationStore.GetOrPrepareAsync(lease, definition, cancellationToken);
        ValidateSnapshot(snapshot, lease, definition);
        while (true)
        {
            if (snapshot.Status == LlmOperationStatus.Verified)
            {
                var value = ReadVerifiedResponse<T>(snapshot, definition.ParserVersion);
                cancellationToken.ThrowIfCancellationRequested();
                return value;
            }

            if (snapshot.Status == LlmOperationStatus.ManualRecovery)
                throw new DurableOperationUnknownDispatchException(
                    $"Durable LLM operation {snapshot.OperationId} is quarantined for manual recovery.");

            var latest = snapshot.LatestDispatch;
            if (latest?.Status == LlmDispatchStatus.Authorized)
            {
                await QuarantinePersistedUnknownDispatchAsync(
                    lease, snapshot.OperationId, latest.DispatchNo,
                    "persisted_authorized_dispatch_without_observation",
                    "has an authorized dispatch without a durable provider observation");
            }

            if (latest?.Status == LlmDispatchStatus.Indeterminate)
            {
                await QuarantinePersistedUnknownDispatchAsync(
                    lease, snapshot.OperationId, latest.DispatchNo,
                    "persisted_indeterminate_dispatch",
                    "has an indeterminate provider outcome");
            }

            if (latest?.Status == LlmDispatchStatus.RawObserved)
            {
                snapshot = await ParseAndVerifyRawAsync<T>(
                    lease, snapshot, latest, definition.ParserVersion, cancellationToken);
                continue;
            }

            if (latest?.Status == LlmDispatchStatus.Accepted)
                throw new DurableOperationIntegrityException(
                    $"Durable LLM operation {snapshot.OperationId} has an accepted dispatch but is not verified.");

            if (latest is { Status: LlmDispatchStatus.DefinitiveFailure } &&
                !string.Equals(latest.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal))
                throw new DurableOperationException(
                    $"Durable LLM operation {snapshot.OperationId} failed definitively ({latest.ErrorCode ?? "unknown"}).");

            if (snapshot.AuthorizedDispatches >= _maxOperationDispatches)
                throw new DurableOperationException(
                    $"Durable LLM operation {snapshot.OperationId} exhausted {_maxOperationDispatches} deterministic JSON dispatch attempt(s).");

            var structuredOutputWasRejected = snapshot.Dispatches.Any(item =>
                item.Status == LlmDispatchStatus.DefinitiveFailure &&
                string.Equals(item.ErrorCode, StructuredOutputUnsupportedCode, StringComparison.Ordinal));
            var correction = BuildDurableCorrection(latest, structuredOutputWasRejected);
            var useStructuredOutput = !structuredOutputWasRejected;
            var requestUserPrompt = normalizedUserPrompt + correction;
            EnsureConfigured();
            var reservedInputTokens = (long)_completionLimits.MaxInputTokensPerCall;
            var reservedOutputTokens = (long)_completionLimits.MaxOutputTokensPerCall;
            var reservedTotalTokens = checked(reservedInputTokens + reservedOutputTokens);
            var requestHash = ComputeCanonicalHash(new
            {
                Version = "llm-request/v1",
                definition.RouteModelId,
                RouteFingerprint = definition.RouteFingerprint,
                StructuredOutput = useStructuredOutput,
                Temperature = GetTemperatureIdentity(definition.RouteModelId),
                ReservedInputTokens = reservedInputTokens,
                ReservedOutputTokens = reservedOutputTokens,
                ReservedTotalTokens = reservedTotalTokens,
                SystemPrompt = normalizedSystemPrompt,
                UserPrompt = requestUserPrompt,
                ResponseType = responseType
            });

            await _llmConcurrency.WaitAsync(cancellationToken);
            var providerRequestLease = new ProviderRequestLease(_llmConcurrency, _logger, ProviderRequestMode.Durable);

            try
            {
                snapshot = await _operationStore.GetAsync(lease, operationId, cancellationToken);
                ValidateSnapshot(snapshot, lease, definition);
                if (!CanAuthorizeDispatch(snapshot, _maxOperationDispatches))
                    continue;

                _executionBudget.ConsumeLlmCall();
                var authorization = await _operationStore.AuthorizeDispatchAsync(
                    lease,
                    operationId,
                    new LlmDispatchAttemptDefinition(
                        definition.RouteModelId,
                        definition.RouteFingerprint,
                        useStructuredOutput,
                        requestHash,
                        reservedInputTokens,
                        reservedOutputTokens,
                        reservedTotalTokens),
                    cancellationToken);
                ValidateDispatchAuthorization(authorization);
                if (!authorization.Authorized)
                {
                    RecordLlmTokenBudgetExhaustions(authorization.DenialReasons);
                    throw new AgentBudgetExceededException(lease.RunId, authorization.MaxLlmDispatches);
                }

                ChatMessageContent response;
                try
                {
                    // Everything after durable authorization is treated as an unknown dispatch boundary.
                    // Even local pinned-context creation or cancellation can no longer be retried automatically,
                    // because the authorization record alone cannot prove that no provider request escaped.
                    response = await RunProviderRequestAsync(
                        async requestToken =>
                        {
                            var completion = await _chatCompletionProvider.GetPinnedAsync(
                                definition.RouteModelId,
                                $"durable:{definition.RouteFingerprint}",
                                requestToken);
                            var history = new ChatHistory(normalizedSystemPrompt);
                            history.AddUserMessage(requestUserPrompt);
                            var settings = CreatePromptExecutionSettings(
                                definition.RouteModelId,
                                typeof(T),
                                useStructuredOutput);

                            return await completion.ChatCompletionService.GetChatMessageContentAsync(
                                history, settings, completion.Kernel, requestToken);
                        },
                        cancellationToken,
                        ProviderRequestMode.Durable,
                        providerRequestLease);
                }
                catch (Exception ex) when (FindRequestBufferAdmissionRejected(ex) is not null)
                {
                    var admission = FindRequestBufferAdmissionRejected(ex)!;
                    try
                    {
                        snapshot = await _operationStore.RecordDefinitiveFailureAsync(
                            lease, operationId, authorization.DispatchNo,
                            "local_request_buffer_admission", RequestBufferUnavailableCode, CancellationToken.None);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider request buffer admission failed before network dispatch {authorization.DispatchNo}, " +
                            "but that definitive local observation could not be checkpointed.",
                            new AggregateException(ex, checkpointException));
                    }

                    throw new DurableOperationException(
                        $"Provider request buffer admission failed before network dispatch for durable LLM dispatch " +
                        $"{authorization.DispatchNo} with reason {admission.Failure}.",
                        ex);
                }
                catch (Exception ex) when (FindRequestBodyLimitExceeded(ex) is not null)
                {
                    var bodyLimit = FindRequestBodyLimitExceeded(ex)!;
                    try
                    {
                        snapshot = await _operationStore.RecordDefinitiveFailureAsync(
                            lease, operationId, authorization.DispatchNo,
                            "local_request_body_limit", RequestBodyTooLargeCode, CancellationToken.None);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider request exceeded the frozen pre-dispatch byte limit for dispatch {authorization.DispatchNo}, " +
                            "but that definitive local observation could not be checkpointed.",
                            new AggregateException(ex, checkpointException));
                    }

                    throw new DurableOperationException(
                        $"Provider request exceeded the frozen {bodyLimit.MaximumBytes} byte limit before network dispatch " +
                        $"for durable LLM dispatch {authorization.DispatchNo}; observed at least {bodyLimit.ObservedBytes} bytes.",
                        ex);
                }
                catch (Exception ex) when (FindResponseBufferAdmissionRejected(ex) is not null)
                {
                    var admission = FindResponseBufferAdmissionRejected(ex)!;
                    try
                    {
                        snapshot = await _operationStore.RecordDefinitiveFailureAsync(
                            lease, operationId, authorization.DispatchNo,
                            "local_response_buffer_admission", ResponseBufferUnavailableCode, CancellationToken.None);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider response buffer admission failed after response headers for dispatch {authorization.DispatchNo}, " +
                            "but that definitive local observation could not be checkpointed.",
                            new AggregateException(ex, checkpointException));
                    }

                    throw new DurableOperationException(
                        $"Provider response buffer admission failed after response headers for durable LLM dispatch " +
                        $"{authorization.DispatchNo} with reason {admission.Failure}; automatic resend is prohibited.",
                        ex);
                }
                catch (Exception ex) when (FindResponseBodyLimitExceeded(ex) is not null)
                {
                    var bodyLimit = FindResponseBodyLimitExceeded(ex)!;
                    try
                    {
                        snapshot = await _operationStore.RecordDefinitiveFailureAsync(
                            lease, operationId, authorization.DispatchNo,
                            "local_response_body_limit", RawResponseTooLargeCode, CancellationToken.None);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider response exceeded the frozen byte limit for dispatch {authorization.DispatchNo}, " +
                            "but that definitive local observation could not be checkpointed.",
                            new AggregateException(ex, checkpointException));
                    }

                    throw new DurableOperationException(
                        $"Provider response exceeded the frozen {bodyLimit.MaximumBytes} byte limit for durable LLM " +
                        $"dispatch {authorization.DispatchNo}; observed at least {bodyLimit.ObservedBytes} bytes.",
                        ex);
                }
                catch (HttpOperationException ex) when (
                    useStructuredOutput && IsStructuredOutputCompatibilityFailure(ex))
                {
                    try
                    {
                        snapshot = await _operationStore.RecordDefinitiveFailureAsync(
                            lease, operationId, authorization.DispatchNo,
                            "provider_http_definitive", StructuredOutputUnsupportedCode, CancellationToken.None);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider definitively rejected structured output for dispatch {authorization.DispatchNo}, but that observation could not be checkpointed.",
                            new AggregateException(ex, checkpointException));
                    }

                    TryLog(() => _logger.LogWarning(
                        "Durable LLM route {ModelId} rejected structured output (HTTP {StatusCode}); dispatch {DispatchNo} may safely fall back.",
                        definition.RouteModelId, ex.StatusCode, authorization.DispatchNo));
                    continue;
                }
                catch (HttpOperationException ex) when (IsDefinitiveHttpFailure(ex))
                {
                    try
                    {
                        await _operationStore.RecordDefinitiveFailureAsync(
                            lease, operationId, authorization.DispatchNo,
                            "provider_http_definitive", $"http_{(int?)ex.StatusCode ?? 0}", CancellationToken.None);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider definitively rejected durable LLM dispatch {authorization.DispatchNo}, but that observation could not be checkpointed.",
                            new AggregateException(ex, checkpointException));
                    }

                    throw new DurableOperationException(
                        $"Provider definitively rejected durable LLM dispatch {authorization.DispatchNo} with HTTP {ex.StatusCode}.", ex);
                }
                catch (Exception ex) when (ex is not DurableOperationException)
                {
                    try
                    {
                        await RecordIndeterminateAndQuarantineAsync(
                            lease, operationId, authorization.DispatchNo, ex);
                    }
                    catch (Exception checkpointException) when (checkpointException is not DurableOperationException)
                    {
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider outcome is unknown for durable LLM dispatch {authorization.DispatchNo}, and the manual-recovery checkpoint also failed.",
                            new AggregateException(ex, checkpointException));
                    }

                    throw new DurableOperationUnknownDispatchException(
                        $"Provider outcome is unknown for durable LLM dispatch {authorization.DispatchNo}; automatic resend is prohibited.", ex);
                }

                if (!TryExtractTokenUsage(
                        response,
                        reservedInputTokens,
                        reservedOutputTokens,
                        reservedTotalTokens,
                        out var usage,
                        out var usageFailureCode))
                {
                    RecordLlmTokenUsageFailure(usageFailureCode);
                    throw await CreateTokenUsageRecoveryExceptionAsync(
                        lease,
                        operationId,
                        authorization.DispatchNo,
                        usageFailureCode);
                }

                var content = response.Content ?? string.Empty;
                try
                {
                    await _durabilityCheckpoint.AfterProviderResponseBeforeCheckpointAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not DurableOperationException)
                {
                    throw new DurableOperationUnknownDispatchException(
                        $"Provider returned durable LLM dispatch {authorization.DispatchNo}, but execution stopped before its raw response checkpoint.", ex);
                }

                if (content.Length > _completionLimits.MaxResponseCharacters)
                {
                    try
                    {
                        var settlement = await _operationStore.RecordDefinitiveFailureWithUsageAsync(
                            lease, operationId, authorization.DispatchNo,
                            "local_response_limit", RawResponseTooLargeCode, usage, CancellationToken.None);
                        if (settlement.WasNewlySettled)
                            RecordLlmTokensSettled(usage);
                    }
                    catch (DurableOperationDeterminismException)
                    {
                        AgentDiagnostics.TryRecordLlmTokenSettlementConflict();
                        throw;
                    }
                    catch (DurableOperationException)
                    {
                        AgentDiagnostics.TryRecordLlmTokenSettlementError();
                        throw;
                    }
                    catch (Exception checkpointException)
                    {
                        AgentDiagnostics.TryRecordLlmTokenSettlementError();
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider returned oversized durable LLM dispatch {authorization.DispatchNo}, " +
                            "but the definitive local-limit observation could not be checkpointed.",
                            checkpointException);
                    }

                    throw new DurableOperationException(
                        $"Provider returned {content.Length} characters for durable LLM dispatch " +
                        $"{authorization.DispatchNo}, above the configured limit {_completionLimits.MaxResponseCharacters}.");
                }

                if (!DurableLlmPayloadLimits.IsWellFormedUtf16(content))
                {
                    try
                    {
                        var settlement = await _operationStore.RecordDefinitiveFailureWithUsageAsync(
                            lease, operationId, authorization.DispatchNo,
                            "local_response_encoding", RawResponseMalformedUtf16Code, usage, CancellationToken.None);
                        if (settlement.WasNewlySettled)
                            RecordLlmTokensSettled(usage);
                    }
                    catch (DurableOperationDeterminismException)
                    {
                        AgentDiagnostics.TryRecordLlmTokenSettlementConflict();
                        throw;
                    }
                    catch (DurableOperationException)
                    {
                        AgentDiagnostics.TryRecordLlmTokenSettlementError();
                        throw;
                    }
                    catch (Exception checkpointException)
                    {
                        AgentDiagnostics.TryRecordLlmTokenSettlementError();
                        throw new DurableOperationUnknownDispatchException(
                            $"Provider returned malformed UTF-16 for durable LLM dispatch {authorization.DispatchNo}, " +
                            "but the definitive local encoding observation could not be checkpointed.",
                            checkpointException);
                    }

                    throw new DurableOperationException(
                        $"Provider returned malformed UTF-16 for durable LLM dispatch {authorization.DispatchNo}.");
                }

                var rawHash = ComputeHash(content);
                try
                {
                    var settlement = await _operationStore.RecordRawResponseAsync(
                        lease,
                        operationId,
                        authorization.DispatchNo,
                        content,
                        rawHash,
                        usage,
                        CancellationToken.None);
                    snapshot = settlement.Snapshot;
                    if (settlement.WasNewlySettled)
                        RecordLlmTokensSettled(usage);
                }
                catch (DurableOperationDeterminismException)
                {
                    AgentDiagnostics.TryRecordLlmTokenSettlementConflict();
                    throw;
                }
                catch (DurableOperationException)
                {
                    AgentDiagnostics.TryRecordLlmTokenSettlementError();
                    throw;
                }
                catch (Exception ex)
                {
                    AgentDiagnostics.TryRecordLlmTokenSettlementError();
                    throw new DurableOperationUnknownDispatchException(
                        $"Provider returned durable LLM dispatch {authorization.DispatchNo}, but its raw response could not be checkpointed.", ex);
                }

                TryLog(() => _logger.LogInformation(
                    "Durable agent model response checkpointed: purpose={Purpose}, responseType={ResponseType}, model={ModelId}, operation={OperationId}, dispatch={DispatchNo}.",
                    purpose, responseType, definition.RouteModelId, operationId, authorization.DispatchNo));
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                providerRequestLease.Dispose();
            }
        }
    }

    private async Task<LlmOperationSnapshot> ParseAndVerifyRawAsync<T>(
        AgentJournalExecutionLease lease,
        LlmOperationSnapshot snapshot,
        LlmDispatchSnapshot dispatch,
        string parserVersion,
        CancellationToken cancellationToken)
    {
        var raw = dispatch.RawResponse ?? throw new DurableOperationIntegrityException(
            $"Durable LLM dispatch {dispatch.DispatchNo} is RawObserved without a raw response.");
        if (!DurableLlmPayloadLimits.IsWellFormedUtf16(raw))
            throw new DurableOperationIntegrityException(
                $"Durable LLM dispatch {dispatch.DispatchNo} raw response contains malformed UTF-16.");
        var expectedRawHash = ComputeHash(raw);
        if (!string.Equals(expectedRawHash, dispatch.RawResponseHash, StringComparison.Ordinal))
            throw new DurableOperationIntegrityException(
                $"Durable LLM dispatch {dispatch.DispatchNo} raw response hash does not match its payload.");

        try
        {
            if (raw.Length > _completionLimits.MaxResponseCharacters)
            {
                TryLog(() => _logger.LogWarning(
                    "Durable LLM dispatch {DispatchNo} contains {ResponseCharacters} raw characters, above the configured limit {MaximumCharacters}.",
                    dispatch.DispatchNo, raw.Length, _completionLimits.MaxResponseCharacters));
                return await _operationStore.RecordRejectedAsync(
                    lease, snapshot.OperationId, dispatch.DispatchNo,
                    "local_response_limit", RawResponseTooLargeCode, cancellationToken);
            }

            var parsed = DeserializeProviderResponse<T>(raw, parserVersion, dispatch.StructuredOutput);
            if (!CanonicalJsonV1.TrySerializeWithinCharacterLimit(
                    parsed, DurableLlmPayloadLimits.MaximumParsedResponseCharacters,
                    out var canonical, out var canonicalCharacters))
            {
                TryLog(() => _logger.LogWarning(
                    "Durable LLM dispatch {DispatchNo} canonicalized to {ResponseCharacters} characters, above the durable parsed-response limit {MaximumCharacters}.",
                    dispatch.DispatchNo, canonicalCharacters, DurableLlmPayloadLimits.MaximumParsedResponseCharacters));
                return await _operationStore.RecordRejectedAsync(
                    lease, snapshot.OperationId, dispatch.DispatchNo,
                    "local_response_limit", CanonicalResponseTooLargeCode, cancellationToken);
            }

            var replayed = DeserializeCanonicalResponse<T>(canonical, parserVersion);
            if (!CanonicalJsonV1.TrySerializeWithinCharacterLimit(
                    replayed, DurableLlmPayloadLimits.MaximumParsedResponseCharacters,
                    out var replayCanonical, out _) ||
                !string.Equals(replayCanonical, canonical, StringComparison.Ordinal))
                throw new JsonException(
                    $"Parsed response is not stable under {CanonicalJsonV1.VersionName} replay.");

            var parsedHash = ComputeHash(canonical);
            return await _operationStore.VerifyAsync(
                lease, snapshot.OperationId, dispatch.DispatchNo,
                canonical, parsedHash, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Parser exceptions can contain private response fields or values; never send them to log sinks.
            TryLog(() => _logger.LogWarning(
                "Durable LLM dispatch {DispatchNo} failed local JSON verification; raw response remains checkpointed.",
                dispatch.DispatchNo));
            return await _operationStore.RecordRejectedAsync(
                lease, snapshot.OperationId, dispatch.DispatchNo,
                "local_json_verification", JsonValidationRejectedCode, cancellationToken);
        }
    }

    private T ReadVerifiedResponse<T>(LlmOperationSnapshot snapshot, string parserVersion)
    {
        var parsed = snapshot.ParsedResponse ?? throw new DurableOperationIntegrityException(
            $"Verified durable LLM operation {snapshot.OperationId} has no parsed response.");
        // Enforce the durable UTF16 storage contract at this consumer boundary as well as in SQL.
        // Check before hashing/parsing: a valid digest does not admit an oversized store reply.
        if (parsed.Length > DurableLlmPayloadLimits.MaximumParsedResponseCharacters)
            throw new DurableOperationIntegrityException(
                $"Verified durable LLM operation {snapshot.OperationId} exceeds the durable parsed-response limit of " +
                $"{DurableLlmPayloadLimits.MaximumParsedResponseCharacters} characters.");
        if (!DurableLlmPayloadLimits.IsWellFormedUtf16(parsed))
            throw new DurableOperationIntegrityException(
                $"Verified durable LLM operation {snapshot.OperationId} contains malformed UTF-16.");

        var expectedHash = ComputeHash(parsed);
        if (!string.Equals(expectedHash, snapshot.ParsedResponseHash, StringComparison.Ordinal))
            throw new DurableOperationIntegrityException(
                $"Verified durable LLM operation {snapshot.OperationId} parsed response hash does not match its payload.");

        T? value;
        try
        {
            value = DeserializeCanonicalResponse<T>(parsed, parserVersion);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                $"Verified durable LLM operation {snapshot.OperationId} cannot be deserialized under the current response contract.", ex);
        }

        if (value is null)
            throw new DurableOperationIntegrityException(
                $"Verified durable LLM operation {snapshot.OperationId} contains JSON null.");

        if (!CanonicalJsonV1.TrySerializeWithinCharacterLimit(
                value, DurableLlmPayloadLimits.MaximumParsedResponseCharacters,
                out var recanonicalized, out _) ||
            !string.Equals(recanonicalized, parsed, StringComparison.Ordinal))
            throw new DurableOperationIntegrityException(
                $"Verified durable LLM operation {snapshot.OperationId} is not canonical under {CanonicalJsonV1.VersionName}.");

        TryLog(() => _logger.LogInformation(
            "Durable LLM cache hit: operation={OperationId}, responseType={ResponseType}, providerCalls=0.",
            snapshot.OperationId, typeof(T).Name));
        return value;
    }

    private async Task RecordIndeterminateAndQuarantineAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        Exception providerException)
    {
        var failureClass = providerException switch
        {
            OperationCanceledException => "provider_timeout_or_cancellation",
            HttpOperationException => "provider_http_ambiguous",
            HttpRequestException => "provider_network_ambiguous",
            _ => "provider_ambiguous"
        };
        var errorCode = providerException is HttpOperationException http
            ? $"http_{(int?)http.StatusCode ?? 0}"
            : providerException.GetType().Name;

        await _operationStore.RecordIndeterminateAsync(
            lease, operationId, dispatchNo, failureClass, errorCode, CancellationToken.None);
        await _operationStore.MarkManualRecoveryAsync(
            lease, operationId, "provider_outcome_indeterminate", CancellationToken.None);
    }

    private async Task QuarantinePersistedUnknownDispatchAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string reasonCode,
        string outcomeDescription)
    {
        Exception? checkpointFailure = null;
        try
        {
            await _operationStore.MarkManualRecoveryAsync(
                lease, operationId, reasonCode, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not DurableOperationException)
        {
            checkpointFailure = ex;
        }

        throw new DurableOperationUnknownDispatchException(
            $"Durable LLM operation {operationId} dispatch {dispatchNo} {outcomeDescription}; automatic resend is prohibited.",
            checkpointFailure);
    }

    private static bool CanAuthorizeDispatch(LlmOperationSnapshot snapshot, int maxOperationDispatches)
    {
        if (snapshot.Status is LlmOperationStatus.Verified or LlmOperationStatus.ManualRecovery)
            return false;
        if (snapshot.AuthorizedDispatches >= maxOperationDispatches)
            return false;

        var latest = snapshot.LatestDispatch;
        return latest is null || latest.Status is LlmDispatchStatus.Rejected or LlmDispatchStatus.DefinitiveFailure;
    }

    private static string BuildDurableCorrection(
        LlmDispatchSnapshot? latest,
        bool structuredOutputWasRejected)
    {
        var compatibility = structuredOutputWasRejected
            ? "\n\n当前模型端点不支持 response_format。请严格只返回一个完整 JSON 对象，不要使用 Markdown，不要添加解释。"
            : string.Empty;
        var validation = latest?.Status == LlmDispatchStatus.Rejected
            ? "\n\n上一次输出未通过严格 JSON 合同。请只返回一个根 JSON 对象；不要使用 Markdown 或解释，不要添加未知/重复字段，并保持字段名和枚举值的精确大小写。"
            : string.Empty;
        return compatibility + validation;
    }

    private static void ValidateDispatchAuthorization(LlmDispatchAuthorization authorization)
    {
        const LlmDispatchDenialReason validReasons =
            LlmDispatchDenialReason.DispatchLimit |
            LlmDispatchDenialReason.InputTokenBudget |
            LlmDispatchDenialReason.OutputTokenBudget |
            LlmDispatchDenialReason.TotalTokenBudget;
        if ((authorization.DenialReasons & ~validReasons) != LlmDispatchDenialReason.None)
        {
            throw new DurableOperationIntegrityException(
                "Durable LLM authorization returned an unknown budget-denial reason.");
        }
        if (authorization.Authorized && authorization.DenialReasons != LlmDispatchDenialReason.None)
        {
            throw new DurableOperationIntegrityException(
                "Authorized durable LLM dispatch cannot contain budget-denial reasons.");
        }
        if (!authorization.Authorized && authorization.DenialReasons == LlmDispatchDenialReason.None)
        {
            throw new DurableOperationIntegrityException(
                "Denied durable LLM dispatch did not identify an authoritative budget reason.");
        }
    }

    private static void RecordLlmTokenBudgetExhaustions(LlmDispatchDenialReason denialReasons)
    {
        if ((denialReasons & LlmDispatchDenialReason.InputTokenBudget) != 0)
            AgentDiagnostics.TryRecordLlmTokenBudgetExhaustion("input");
        if ((denialReasons & LlmDispatchDenialReason.OutputTokenBudget) != 0)
            AgentDiagnostics.TryRecordLlmTokenBudgetExhaustion("output");
        if ((denialReasons & LlmDispatchDenialReason.TotalTokenBudget) != 0)
            AgentDiagnostics.TryRecordLlmTokenBudgetExhaustion("total");
    }

    private static void RecordLlmTokenUsageFailure(string failureCode)
    {
        if (string.Equals(failureCode, ProviderTokenUsageMissingCode, StringComparison.Ordinal))
            AgentDiagnostics.TryRecordLlmTokenUsageMissing();
        else
            AgentDiagnostics.TryRecordLlmTokenUsageInvalid();
    }

    private static void RecordLlmTokensSettled(LlmTokenUsage usage)
    {
        // Emit only when the store confirms this call performed the durable held-to-settled transition.
        // Idempotent settlement writes and snapshot recovery return false and cannot double count.
        AgentDiagnostics.TryRecordLlmTokensSettled("input", usage.InputTokens);
        AgentDiagnostics.TryRecordLlmTokensSettled("output", usage.OutputTokens);
        AgentDiagnostics.TryRecordLlmTokensSettled("total", usage.TotalTokens);
    }
    private static bool TryExtractTokenUsage(
        ChatMessageContent response,
        long reservedInputTokens,
        long reservedOutputTokens,
        long reservedTotalTokens,
        out LlmTokenUsage usage,
        out string failureCode)
    {
        usage = null!;
        if (response.InnerContent is not OpenAI.Chat.ChatCompletion completion || completion.Usage is null)
        {
            failureCode = ProviderTokenUsageMissingCode;
            return false;
        }

        try
        {
            usage = new LlmTokenUsage(
                completion.Usage.InputTokenCount,
                completion.Usage.OutputTokenCount,
                completion.Usage.TotalTokenCount);
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        {
            failureCode = ProviderTokenUsageInvalidCode;
            return false;
        }

        if (usage.InputTokens > reservedInputTokens ||
            usage.OutputTokens > reservedOutputTokens ||
            usage.TotalTokens > reservedTotalTokens)
        {
            failureCode = ProviderTokenUsageExceedsReservationCode;
            return false;
        }

        failureCode = string.Empty;
        return true;
    }

    private async Task<DurableOperationUnknownDispatchException> CreateTokenUsageRecoveryExceptionAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        int dispatchNo,
        string reasonCode)
    {
        try
        {
            await _operationStore.MarkManualRecoveryAsync(
                lease,
                operationId,
                reasonCode,
                CancellationToken.None);
            return new DurableOperationUnknownDispatchException(
                $"Provider returned invalid token accounting for durable LLM dispatch {dispatchNo} " +
                $"({reasonCode}); the operation requires manual recovery and automatic resend is prohibited.");
        }
        catch (Exception checkpointException)
        {
            return new DurableOperationUnknownDispatchException(
                $"Provider returned invalid token accounting for durable LLM dispatch {dispatchNo} " +
                $"({reasonCode}), and the manual-recovery checkpoint failed.",
                checkpointException);
        }
    }

    private static void ValidateLeaseIdentity(AgentJournalExecutionLease lease)
    {
        var expectedRunAttemptId = OperationIdentity.CreateRunAttemptId(lease.JobId, lease.AttemptNo);
        var expectedRunId = OperationIdentity.CreateRunId(lease.JobId, lease.AttemptNo);
        if (lease.RunAttemptId != expectedRunAttemptId || lease.RunId != expectedRunId)
            throw new DurableOperationIntegrityException(
                $"Durable LLM lease identity does not match job {lease.JobId} attempt {lease.AttemptNo}.");
    }

    private static void ValidateOperationContext(LlmOperationContext operation)
    {
        if (string.IsNullOrWhiteSpace(operation.NodeKey) ||
            string.IsNullOrWhiteSpace(operation.ActionKey) ||
            string.IsNullOrWhiteSpace(operation.PromptTemplateId) ||
            string.IsNullOrWhiteSpace(operation.PromptTemplateVersion) ||
            string.IsNullOrWhiteSpace(operation.ResponseContractId) ||
            operation.ResponseContractVersion <= 0 ||
            string.IsNullOrWhiteSpace(operation.ParserVersion) ||
            string.IsNullOrWhiteSpace(operation.ValidatorVersion))
            throw new DurableOperationDeterminismException(
                "Durable LLM operation context is incomplete or unversioned.");

        if (!IsSupportedParserVersion(operation.ParserVersion))
            throw new DurableOperationDeterminismException(
                $"Durable LLM operation requested unsupported parser contract '{operation.ParserVersion}'.");
    }

    private static void ValidateSnapshot(
        LlmOperationSnapshot snapshot,
        AgentJournalExecutionLease lease,
        LlmOperationDefinition definition)
    {
        if (snapshot.OperationId != definition.OperationId ||
            snapshot.RunAttemptId != lease.RunAttemptId ||
            !string.Equals(snapshot.NodeKey, definition.NodeKey, StringComparison.Ordinal) ||
            !string.Equals(snapshot.ActionKey, definition.ActionKey, StringComparison.Ordinal) ||
            !string.Equals(snapshot.InputHash, definition.InputHash, StringComparison.Ordinal))
            throw new DurableOperationIntegrityException(
                $"Durable LLM operation {definition.OperationId} was loaded with a conflicting logical identity.");

        if (!string.Equals(snapshot.RouteModelId, definition.RouteModelId, StringComparison.Ordinal) ||
            !string.Equals(snapshot.RouteFingerprint, definition.RouteFingerprint, StringComparison.Ordinal) ||
            snapshot.StructuredOutput != definition.StructuredOutput)
            throw new DurableOperationDeterminismException(
                $"Durable LLM operation {definition.OperationId} route or output policy changed after preparation.");

        if (snapshot.AuthorizedDispatches < 0 ||
            snapshot.Dispatches.Any(item => item.DispatchNo <= 0) ||
            snapshot.Dispatches.Select(item => item.DispatchNo).Distinct().Count() != snapshot.Dispatches.Count)
            throw new DurableOperationIntegrityException(
                $"Durable LLM operation {definition.OperationId} contains an invalid dispatch sequence.");
    }

    private async ValueTask<IDisposable> AcquireOperationGateAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        OperationGate gate;
        lock (_operationGatesSync)
        {
            if (!_operationGates.TryGetValue(operationId, out gate!))
            {
                gate = new OperationGate();
                _operationGates.Add(operationId, gate);
            }
            gate.ReferenceCount++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            return new OperationGateLease(this, operationId, gate);
        }
        catch
        {
            ReleaseOperationGateReference(operationId, gate, releaseSemaphore: false);
            throw;
        }
    }

    private void ReleaseOperationGateReference(Guid operationId, OperationGate gate, bool releaseSemaphore)
    {
        if (releaseSemaphore)
            gate.Semaphore.Release();

        lock (_operationGatesSync)
        {
            gate.ReferenceCount--;
            if (gate.ReferenceCount == 0)
                _operationGates.Remove(operationId);
        }
    }

    private sealed class OperationGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class OperationGateLease(
        SemanticKernelJsonClient owner,
        Guid operationId,
        OperationGate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseOperationGateReference(operationId, gate, releaseSemaphore: true);
        }
    }

    private async Task<T> CompleteLegacyAsync<T>(
        AgentModelPurpose purpose,
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();

        Exception? lastError = null;
        var correction = string.Empty;
        var useStructuredOutput = Volatile.Read(ref _structuredOutputUnsupported) == 0;
        var excludedModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routingRequest = new AgentModelRequest(
            purpose, systemPrompt.Length + userPrompt.Length, typeof(T).Name);

        for (var attempt = 0; attempt <= _completionLimits.JsonRetryCount; attempt++)
        {
            AgentChatCompletionContext? completion = null;
            var providerResponseObserved = false;
            var history = new ChatHistory(systemPrompt);
            history.AddUserMessage(userPrompt + correction);

            try
            {
                completion = await _chatCompletionProvider.GetAsync(
                    routingRequest, excludedModels, cancellationToken);
                var settings = CreatePromptExecutionSettings(
                    completion.ModelId,
                    typeof(T),
                    useStructuredOutput);

                _executionBudget.ConsumeLlmCall();

                ChatMessageContent response;
                await _llmConcurrency.WaitAsync(cancellationToken);
                var providerRequestLease = new ProviderRequestLease(_llmConcurrency, _logger, ProviderRequestMode.Legacy);
                try
                {
                    response = await RunProviderRequestAsync(
                        requestToken => completion.ChatCompletionService.GetChatMessageContentAsync(
                            history, settings, completion.Kernel, requestToken),
                        cancellationToken,
                        ProviderRequestMode.Legacy,
                        providerRequestLease);
                }
                finally
                {
                    providerRequestLease.Dispose();
                }

                providerResponseObserved = true;
                var content = response.Content ?? string.Empty;
                if (content.Length > _completionLimits.MaxResponseCharacters)
                    throw new JsonException(
                        $"模型响应 {content.Length} 字符，超过上限 {_completionLimits.MaxResponseCharacters}。");

                TryLog(() => _logger.LogInformation(
                    "Agent model completed: purpose={Purpose}, responseType={ResponseType}, model={ModelId}, attempt={Attempt}.",
                    purpose, typeof(T).Name, completion.ModelId, attempt + 1));
                cancellationToken.ThrowIfCancellationRequested();
                return DeserializeProviderResponse<T>(
                    content,
                    LlmJsonParserContracts.StrictSingleObjectV1,
                    useStructuredOutput);
            }
            catch (HttpOperationException ex) when (
                completion is not null && useStructuredOutput && IsStructuredOutputCompatibilityFailure(ex))
            {
                lastError = ex;
                useStructuredOutput = false;
                Interlocked.Exchange(ref _structuredOutputUnsupported, 1);
                correction = "\n\n当前模型端点不支持 response_format。请严格只返回一个完整 JSON 对象，不要使用 Markdown，不要添加解释。";
                TryLog(() => _logger.LogWarning(
                    "模型 {ModelId} 拒绝 JSON Schema（HTTP {StatusCode}），已降级为提示词 JSON 模式。",
                    completion.ModelId, ex.StatusCode));
                if (attempt < _completionLimits.JsonRetryCount)
                    await DelayBeforeRetryAsync(attempt, cancellationToken);
            }
            catch (Exception ex) when (
                completion is not null && FindRequestBufferAdmissionRejected(ex) is not null)
            {
                var admission = FindRequestBufferAdmissionRejected(ex)!;
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 的 provider 请求未取得进程级 request buffer 容量（{AdmissionFailure}）；" +
                    "已在任何网络派发前拒绝并停止自动重试。",
                    completion.ModelId,
                    admission.Failure));
                throw new InvalidOperationException(
                    "模型请求未取得进程级 transport buffer 容量；已在网络派发前拒绝并停止自动重试。",
                    ex);
            }
            catch (Exception ex) when (
                completion is not null && FindRequestBodyLimitExceeded(ex) is not null)
            {
                var bodyLimit = FindRequestBodyLimitExceeded(ex)!;
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 的 provider 请求超过冻结的 {MaximumBytes} 字节正文上限（至少观察到 {ObservedBytes} 字节）；" +
                    "已在任何网络派发前拒绝并停止自动重试。",
                    completion.ModelId,
                    bodyLimit.MaximumBytes,
                    bodyLimit.ObservedBytes));
                throw new InvalidOperationException(
                    "模型请求超过冻结的 transport 正文上限；已在网络派发前拒绝并停止自动重试。",
                    ex);
            }
            catch (Exception ex) when (
                completion is not null && FindResponseBufferAdmissionRejected(ex) is not null)
            {
                var admission = FindResponseBufferAdmissionRejected(ex)!;
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 的 provider 响应未取得进程级 response buffer 容量（{AdmissionFailure}）；" +
                    "provider 可能已执行或计费，已停止自动重试。",
                    completion.ModelId,
                    admission.Failure));
                throw new InvalidOperationException(
                    "模型响应未取得进程级缓冲容量；远端执行和计费状态不能由本地准入结果证明，已停止自动重试。",
                    ex);
            }
            catch (Exception ex) when (
                completion is not null && FindResponseBodyLimitExceeded(ex) is not null)
            {
                var bodyLimit = FindResponseBodyLimitExceeded(ex)!;
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 的 provider 响应超过冻结的 {MaximumBytes} 字节正文上限（至少观察到 {ObservedBytes} 字节）；" +
                    "已主动中止读取并停止自动重试。",
                    completion.ModelId,
                    bodyLimit.MaximumBytes,
                    bodyLimit.ObservedBytes));
                throw new InvalidOperationException(
                    "模型响应超过冻结的 transport 正文上限；已停止自动重试。",
                    ex);
            }
            catch (ProviderRequestHardDeadlineExceededException ex) when (completion is not null)
            {
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 超过硬截止时间且 provider 请求仍未结算；已停止自动重试，避免未知请求重复派发。",
                    completion.ModelId));
                throw new InvalidOperationException(
                    "模型请求超过硬截止时间且结果未知；为避免重复派发，已停止自动重试。",
                    ex);
            }
            catch (OperationCanceledException ex) when (
                completion is not null && !cancellationToken.IsCancellationRequested)
            {
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 在 provider 响应被观察前取消；远端结果未知，已停止自动重试。",
                    completion.ModelId));
                throw new InvalidOperationException(
                    "模型请求在响应被观察前取消且远端结果未知；为避免重复派发，已停止自动重试。",
                    ex);
            }
            catch (HttpOperationException ex) when (
                completion is not null && !providerResponseObserved)
            {
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 在 provider 响应被观察前返回 HTTP {StatusCode}；远端执行结果未获幂等证明，已停止自动重试。",
                    completion.ModelId,
                    ex.StatusCode));
                throw new InvalidOperationException(
                    "模型请求在响应被观察前失败且远端结果没有幂等证明；为避免重复派发，已停止自动重试。",
                    ex);
            }
            catch (Exception ex) when (
                completion is not null &&
                !providerResponseObserved &&
                ex is not OperationCanceledException and not AgentBudgetExceededException)
            {
                TryLog(() => _logger.LogError(
                    "模型 {ModelId} 在 provider 响应被观察前失败；远端结果未知，已停止自动重试。",
                    completion.ModelId));
                throw new InvalidOperationException(
                    "模型请求在响应被观察前失败且远端结果未知；为避免重复派发，已停止自动重试。",
                    ex);
            }
            catch (Exception ex) when (
                completion is not null &&
                providerResponseObserved &&
                ex is not OperationCanceledException and not AgentBudgetExceededException)
            {
                lastError = ex;
                excludedModels.Add(completion.ModelId);
                correction = "\n\n上一次输出未通过严格 JSON 合同。请只返回一个根 JSON 对象；不要使用 Markdown 或解释，不要添加未知/重复字段，并保持字段名和枚举值的精确大小写。";
                // Keep the native terminal error above, but do not export its model-controlled contents to logs.
                if (attempt < _completionLimits.JsonRetryCount)
                    TryLog(() => _logger.LogWarning(
                        "模型 {ModelId} 的完整响应已观察但本地输出校验失败；下次重试将自主切换备用模型。",
                        completion.ModelId));
            }
        }

        throw new InvalidOperationException(
            $"可用模型连续 {_completionLimits.JsonRetryCount + 1} 次未返回有效的 {typeof(T).Name} JSON。",
            lastError);
    }

    private async Task<T> RunProviderRequestAsync<T>(
        Func<CancellationToken, Task<T>> request,
        CancellationToken callerCancellationToken,
        ProviderRequestMode mode,
        ProviderRequestLease providerRequestLease)
    {
        var providerCancellation = new ProviderCancellationController(_logger);
        var providerToken = providerCancellation.Token;
        var requestTask = Task.Run(() => request(providerToken), CancellationToken.None);
        using var deadlineCancellation = new CancellationTokenSource();
        var softDeadlineTask = Task.Delay(_providerRequestTimeout, deadlineCancellation.Token);
        var hardDeadline = _providerRequestTimeout + _providerCancellationGrace;
        var hardDeadlineTask = Task.Delay(hardDeadline, deadlineCancellation.Token);
        ObserveInBackground(SignalSoftCancellationAsync(
            softDeadlineTask,
            requestTask,
            providerCancellation));
        var resourcesTransferred = false;

        try
        {
            var completed = await Task.WhenAny(requestTask, hardDeadlineTask)
                .WaitAsync(callerCancellationToken);
            if (ReferenceEquals(completed, requestTask))
                return await requestTask;

            if (requestTask.IsCompleted)
                return await requestTask;

            providerRequestLease.TransferUntilSettlement(requestTask, providerCancellation, ProviderAbandonmentReason.HardDeadline);
            resourcesTransferred = true;
            RecordProviderRequestAbandonment(mode, ProviderAbandonmentReason.HardDeadline);
            providerCancellation.Signal();
            throw new ProviderRequestHardDeadlineExceededException(
                $"Provider request did not settle within the configured {_providerRequestTimeout:c} timeout and {_providerCancellationGrace:c} cancellation grace.");
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            if (!requestTask.IsCompleted)
            {
                providerRequestLease.TransferUntilSettlement(requestTask, providerCancellation, ProviderAbandonmentReason.CallerCancelled);
                resourcesTransferred = true;
                RecordProviderRequestAbandonment(mode, ProviderAbandonmentReason.CallerCancelled);
                providerCancellation.Signal();
            }
            else
            {
                ObserveInBackground(requestTask);
            }
            throw;
        }
        finally
        {
            deadlineCancellation.Cancel();
            if (!resourcesTransferred)
                providerCancellation.ReleaseAfterRequestSettlement();
        }
    }

    private static async Task SignalSoftCancellationAsync(
        Task softDeadlineTask,
        Task requestTask,
        ProviderCancellationController providerCancellation)
    {
        try
        {
            await softDeadlineTask;
            if (!requestTask.IsCompleted)
                providerCancellation.Signal();
        }
        catch (OperationCanceledException)
        {
            // The provider settled or the logical caller left before the soft deadline.
        }
    }

    private static void ObserveInBackground(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void RecordProviderRequestAbandonment(
        ProviderRequestMode mode,
        ProviderAbandonmentReason reason) =>
        TryRecordProviderMetric(
            () => AgentDiagnostics.LlmProviderRequestAbandonments.Add(
                1,
                new KeyValuePair<string, object?>("mode", GetProviderModeTag(mode)),
                new KeyValuePair<string, object?>("reason", GetProviderAbandonmentReasonTag(reason))),
            AgentDiagnostics.LlmProviderRequestAbandonments.Name);

    private static void RecordProviderSlotInUseChange(
        ProviderRequestMode mode,
        long delta,
        ILogger<SemanticKernelJsonClient> logger)
    {
        if (AgentDiagnostics.TryChangeLlmProviderSlotsInUse(GetProviderModeTag(mode), delta))
            return;

        TryLogProviderMetricStateFailure(logger, AgentDiagnostics.LlmProviderSlotsInUse.Name);
    }

    private static void RecordProviderRetainedSlotChange(
        ProviderRequestMode mode,
        ProviderAbandonmentReason reason,
        long delta,
        ILogger<SemanticKernelJsonClient> logger)
    {
        if (AgentDiagnostics.TryChangeLlmProviderSlotsAbandonedRetained(
                GetProviderModeTag(mode),
                GetProviderAbandonmentReasonTag(reason),
                delta))
        {
            return;
        }

        TryLogProviderMetricStateFailure(logger, AgentDiagnostics.LlmProviderSlotsAbandonedRetained.Name);
    }

    private static void TryLogProviderMetricStateFailure(
        ILogger<SemanticKernelJsonClient> logger,
        string metricName) =>
        TryLog(() => logger.LogCritical(
            "Provider concurrency state rejected an invalid transition for metric {MetricName}.",
            metricName));

    private void TryRecordProviderMetric(Action record, string metricName) =>
        TryRecordProviderMetric(record, metricName, _logger);

    private static void TryRecordProviderMetric(
        Action record,
        string metricName,
        ILogger<SemanticKernelJsonClient> logger)
    {
        try
        {
            record();
        }
        catch (Exception ex)
        {
            TryLog(() => logger.LogWarning(
                ex,
                "Provider telemetry instrument {MetricName} rejected a measurement.",
                metricName));
        }
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Diagnostics must never drive retries, durable recovery, concurrency ownership, or dispatch accounting.
        }
    }

    private static string GetProviderModeTag(ProviderRequestMode mode) => mode switch
    {
        ProviderRequestMode.Durable => "durable",
        ProviderRequestMode.Legacy => "legacy",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown provider request mode.")
    };

    private static string GetProviderAbandonmentReasonTag(ProviderAbandonmentReason reason) => reason switch
    {
        ProviderAbandonmentReason.HardDeadline => "hard-deadline",
        ProviderAbandonmentReason.CallerCancelled => "caller-cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown provider abandonment reason.")
    };

    private static TimeSpan GetProviderRequestTimeout(OpenAIOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ValidateProductionRanges();
        return TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
    }

    private static void EnsurePositive(TimeSpan value, string parameterName)
    {
        if (value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(parameterName);
    }

    private sealed class ProviderRequestLease : IDisposable
    {
        private const int CallerOwned = 1;
        private const int SettlementOwned = 2;
        private readonly SemaphoreSlim _semaphore;
        private readonly ILogger<SemanticKernelJsonClient> _logger;
        private readonly ProviderRequestMode _mode;
        private ProviderAbandonmentReason? _abandonmentReason;
        private int _state = CallerOwned;

        public ProviderRequestLease(
            SemaphoreSlim semaphore,
            ILogger<SemanticKernelJsonClient> logger,
            ProviderRequestMode mode)
        {
            _semaphore = semaphore;
            _logger = logger;
            _mode = mode;
            RecordProviderSlotInUseChange(_mode, 1, _logger);
        }

        public void TransferUntilSettlement(
            Task requestTask,
            ProviderCancellationController providerCancellation,
            ProviderAbandonmentReason reason)
        {
            if (Interlocked.CompareExchange(ref _state, SettlementOwned, CallerOwned) != CallerOwned)
                throw new InvalidOperationException("Provider request lease ownership was already transferred or released.");

            _abandonmentReason = reason;
            RecordProviderRetainedSlotChange(_mode, reason, 1, _logger);
            try
            {
                _ = requestTask.ContinueWith(
                    static (completed, state) =>
                    {
                        var settlement = (ProviderSettlementState)state!;
                        settlement.Lease.Settle(completed, settlement.ProviderCancellation);
                    },
                    new ProviderSettlementState(this, providerCancellation),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch
            {
                RecordProviderRetainedSlotChange(_mode, reason, -1, _logger);
                _abandonmentReason = null;
                Interlocked.CompareExchange(ref _state, CallerOwned, SettlementOwned);
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _state, 0, CallerOwned) != CallerOwned)
                return;

            try
            {
                _semaphore.Release();
                RecordProviderSlotInUseChange(_mode, -1, _logger);
            }
            catch (Exception ex)
            {
                TryLog(() => _logger.LogCritical(
                    ex,
                    "Provider request caller could not release its LLM concurrency slot."));
            }
        }

        private void Settle(Task requestTask, ProviderCancellationController providerCancellation)
        {
            if (requestTask.IsFaulted)
                _ = requestTask.Exception;

            try
            {
                providerCancellation.ReleaseAfterRequestSettlement();
            }
            catch (Exception ex)
            {
                TryLog(() => _logger.LogCritical(
                    ex,
                    "Provider request settlement could not release its cancellation resources."));
            }
            finally
            {
                if (Interlocked.CompareExchange(ref _state, 0, SettlementOwned) != SettlementOwned)
                {
                    TryLog(() => _logger.LogCritical(
                        "Provider request settlement observed an invalid concurrency lease state."));
                }
                else
                {
                    try
                    {
                        _semaphore.Release();
                        if (_abandonmentReason is { } reason)
                        {
                            RecordProviderRetainedSlotChange(_mode, reason, -1, _logger);
                        }
                        else
                        {
                            TryLog(() => _logger.LogCritical(
                                "Provider request settlement lost its abandonment reason."));
                        }
                        RecordProviderSlotInUseChange(_mode, -1, _logger);
                    }
                    catch (Exception ex)
                    {
                        TryLog(() => _logger.LogCritical(
                            ex,
                            "Provider request settlement could not release its LLM concurrency slot."));
                    }
                }
            }
        }

        private sealed record ProviderSettlementState(
            ProviderRequestLease Lease,
            ProviderCancellationController ProviderCancellation);
    }

    private sealed class ProviderCancellationController
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _source;
        private readonly CancellationToken _token;
        private readonly ILogger<SemanticKernelJsonClient> _logger;
        private Task? _cancellationTask;
        private bool _released;

        public ProviderCancellationController(ILogger<SemanticKernelJsonClient> logger)
        {
            _logger = logger;
            _source = new CancellationTokenSource();
            _token = _source.Token;
        }

        public CancellationToken Token => _token;

        public void Signal()
        {
            Task? cancellationTask;
            lock (_sync)
            {
                if (_released || _cancellationTask is not null)
                    return;

                try
                {
                    cancellationTask = _source.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                _cancellationTask = cancellationTask;
            }

            ObserveCancellationInBackground(cancellationTask, _logger);
        }

        public void ReleaseAfterRequestSettlement()
        {
            Task? cancellationTask;
            lock (_sync)
            {
                if (_released)
                    return;
                _released = true;
                cancellationTask = _cancellationTask;
            }

            if (cancellationTask is null || cancellationTask.IsCompleted)
            {
                _source.Dispose();
                return;
            }

            _ = cancellationTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                _source,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ObserveCancellationInBackground(
            Task cancellationTask,
            ILogger<SemanticKernelJsonClient> logger) =>
            _ = cancellationTask.ContinueWith(
                static (completed, state) =>
                {
                    if (completed.Exception is { } exception)
                    {
                        ((ILogger<SemanticKernelJsonClient>)state!).LogWarning(
                            exception,
                            "Provider cancellation callback failed while settling an LLM request.");
                    }
                },
                logger,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }

    private sealed class ProviderRequestHardDeadlineExceededException(string message)
        : TimeoutException(message);

    private void EnsureConfigured()
    {
        if (!_apiKeyConfigured)
            throw new InvalidOperationException("OpenAI 配置不完整。请配置 OpenAI:ApiKey。");
    }

    private static string NormalizePrompt(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC);
    }

    private static string ComputeCanonicalHash<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(CanonicalJsonV1.SerializeToUtf8Bytes(value))).ToLowerInvariant();

    private static string ComputeHash(string value) =>
        Utf8ContentHash.ComputeSha256(value);

    private static OpenAIRequestBufferAdmissionRejectedException? FindRequestBufferAdmissionRejected(
        Exception exception,
        int depth = 0)
    {
        if (depth > 16)
            return null;
        if (exception is OpenAIRequestBufferAdmissionRejectedException admission)
            return admission;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                var match = FindRequestBufferAdmissionRejected(inner, depth + 1);
                if (match is not null)
                    return match;
            }
        }

        return exception.InnerException is null
            ? null
            : FindRequestBufferAdmissionRejected(exception.InnerException, depth + 1);
    }

    private static OpenAIResponseBufferAdmissionRejectedException? FindResponseBufferAdmissionRejected(
        Exception exception,
        int depth = 0)
    {
        if (depth > 16)
            return null;
        if (exception is OpenAIResponseBufferAdmissionRejectedException admission)
            return admission;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                var match = FindResponseBufferAdmissionRejected(inner, depth + 1);
                if (match is not null)
                    return match;
            }
        }

        return exception.InnerException is null
            ? null
            : FindResponseBufferAdmissionRejected(exception.InnerException, depth + 1);
    }

    private static OpenAIRequestBodyLimitExceededException? FindRequestBodyLimitExceeded(
        Exception exception,
        int depth = 0)
    {
        if (depth > 16)
            return null;
        if (exception is OpenAIRequestBodyLimitExceededException bodyLimit)
            return bodyLimit;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                var match = FindRequestBodyLimitExceeded(inner, depth + 1);
                if (match is not null)
                    return match;
            }
        }

        return exception.InnerException is null
            ? null
            : FindRequestBodyLimitExceeded(exception.InnerException, depth + 1);
    }

    private static OpenAIResponseBodyLimitExceededException? FindResponseBodyLimitExceeded(
        Exception exception,
        int depth = 0)
    {
        if (depth > 16)
            return null;
        if (exception is OpenAIResponseBodyLimitExceededException bodyLimit)
            return bodyLimit;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                var match = FindResponseBodyLimitExceeded(inner, depth + 1);
                if (match is not null)
                    return match;
            }
        }

        return exception.InnerException is null
            ? null
            : FindResponseBodyLimitExceeded(exception.InnerException, depth + 1);
    }

    private OpenAIPromptExecutionSettings CreatePromptExecutionSettings(
        string modelId,
        Type responseType,
        bool useStructuredOutput)
    {
        var settings = new OpenAIPromptExecutionSettings
        {
            MaxTokens = _completionLimits.MaxOutputTokensPerCall
        };
        if (ShouldSendTemperature(modelId))
            settings.Temperature = DefaultTemperature;
        if (useStructuredOutput)
            settings.ResponseFormat = CreateCanonicalStructuredOutputResponseFormat(responseType);
        return settings;
    }

    private static string GetTemperatureIdentity(string modelId) =>
        ShouldSendTemperature(modelId) ? DefaultTemperatureIdentity : OmittedTemperatureIdentity;

    private static bool ShouldSendTemperature(string modelId) =>
        !string.Equals(modelId, CodexAutoReviewModelId, StringComparison.OrdinalIgnoreCase);

    private static bool IsStructuredOutputCompatibilityFailure(HttpOperationException exception) =>
        exception.StatusCode is HttpStatusCode.BadRequest or
            HttpStatusCode.Forbidden or
            HttpStatusCode.UnprocessableEntity;

    private static bool IsDefinitiveHttpFailure(HttpOperationException exception) =>
        exception.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError &&
        exception.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests;

    private async Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var baseDelay = Math.Max(0, _completionLimits.RetryBaseDelayMilliseconds);
        if (baseDelay == 0) return;

        var maximumDelay = Math.Max(baseDelay, Math.Max(1, _completionLimits.RetryMaxDelaySeconds) * 1000);
        var exponentialDelay = baseDelay * Math.Pow(2, Math.Min(attempt, 10));
        var boundedDelay = (int)Math.Min(maximumDelay, exponentialDelay);
        var jitter = Random.Shared.Next(0, Math.Max(1, boundedDelay / 4 + 1));
        await Task.Delay(TimeSpan.FromMilliseconds(boundedDelay + jitter), cancellationToken);
    }

    internal static JsonElement CreateCanonicalStructuredOutputSchema(Type responseType)
    {
        ArgumentNullException.ThrowIfNull(responseType);
        return GetStructuredOutputContract(responseType).Schema.Clone();
    }

    private static StructuredOutputContract GetStructuredOutputContract(Type responseType) =>
        StructuredOutputContracts.GetOrAdd(responseType, static type =>
        {
            var inferredSchema = AIJsonUtilities.CreateJsonSchema(
                type: type,
                description: null,
                hasDefaultValue: false,
                defaultValue: null,
                serializerOptions: StructuredOutputSchemaJsonOptions,
                inferenceOptions: StrictSchemaOptions);
            if (inferredSchema.ValueKind != JsonValueKind.Object ||
                !inferredSchema.TryGetProperty("anyOf", out var alternatives) ||
                alternatives.ValueKind != JsonValueKind.Array)
                return new StructuredOutputContract(inferredSchema.Clone(), UsesEnvelope: false);

            // OpenAI strict structured output permits a polymorphic anyOf beneath a
            // property, but every object schema with properties must be independently
            // typed and closed. The exporter puts type=object on the outer union shell
            // instead of its derived alternatives; compatible providers reject both
            // that shell and alternatives whose object type is only implicit.
            var polymorphicUnionSchema = CreatePolymorphicUnionSchema(alternatives);
            var envelopeSchema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new Dictionary<string, JsonElement>
                {
                    ["result"] = polymorphicUnionSchema
                },
                required = new[] { "result" },
                additionalProperties = false
            });
            return new StructuredOutputContract(envelopeSchema, UsesEnvelope: true);
        });

    private static JsonElement CreatePolymorphicUnionSchema(JsonElement alternatives)
    {
        var normalizedAlternatives = new List<JsonElement>();
        foreach (var alternative in alternatives.EnumerateArray())
        {
            if (alternative.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Polymorphic structured-output alternatives must be objects.");

            var normalizedAlternative = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["type"] = JsonSerializer.SerializeToElement("object")
            };
            var foundProperties = false;
            foreach (var property in alternative.EnumerateObject())
            {
                if (string.Equals(property.Name, "type", StringComparison.Ordinal))
                {
                    if (property.Value.ValueKind != JsonValueKind.String ||
                        !string.Equals(property.Value.GetString(), "object", StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            "Polymorphic structured-output alternatives must use type=object.");
                    continue;
                }

                if (string.Equals(property.Name, "properties", StringComparison.Ordinal))
                {
                    normalizedAlternative.Add(
                        property.Name,
                        NormalizePolymorphicDiscriminatorProperties(property.Value));
                    foundProperties = true;
                    continue;
                }

                normalizedAlternative.Add(property.Name, property.Value.Clone());
            }

            if (!foundProperties)
                throw new InvalidOperationException(
                    "Polymorphic structured-output alternatives must define properties.");

            normalizedAlternatives.Add(JsonSerializer.SerializeToElement(normalizedAlternative));
        }

        return JsonSerializer.SerializeToElement(new
        {
            anyOf = normalizedAlternatives
        });
    }

    private static JsonElement NormalizePolymorphicDiscriminatorProperties(JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                "Polymorphic structured-output alternative properties must be an object.");

        var normalizedProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var foundDiscriminator = false;
        foreach (var property in properties.EnumerateObject())
        {
            if (!string.Equals(property.Name, "type", StringComparison.Ordinal))
            {
                normalizedProperties.Add(property.Name, property.Value.Clone());
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Object ||
                !property.Value.TryGetProperty("const", out var discriminator) ||
                discriminator.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(discriminator.GetString()))
                throw new InvalidOperationException(
                    "Polymorphic structured-output alternatives must define a string discriminator const.");

            normalizedProperties.Add(
                property.Name,
                JsonSerializer.SerializeToElement(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["type"] = "string",
                    ["const"] = discriminator.GetString()!
                }));
            foundDiscriminator = true;
        }

        if (!foundDiscriminator)
            throw new InvalidOperationException(
                "Polymorphic structured-output alternatives must define a type discriminator.");

        return JsonSerializer.SerializeToElement(normalizedProperties);
    }

    private static OpenAI.Chat.ChatResponseFormat CreateCanonicalStructuredOutputResponseFormat(Type responseType)
    {
        var schema = CreateCanonicalStructuredOutputSchema(responseType);
        return OpenAI.Chat.ChatResponseFormat.CreateJsonSchemaFormat(
            jsonSchemaFormatName: CreateStructuredOutputSchemaName(responseType),
            jsonSchema: BinaryData.FromString(schema.GetRawText()),
            jsonSchemaFormatDescription: null,
            jsonSchemaIsStrict: true);
    }

    private static string CreateStructuredOutputSchemaName(Type responseType)
    {
        const string prefix = "coding_agent_";
        var name = new StringBuilder(prefix.Length + responseType.Name.Length);
        name.Append(prefix);
        foreach (var character in responseType.Name)
            name.Append(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' ? character : '_');

        return name.Length <= 64 ? name.ToString() : name.ToString(0, 64);
    }

    internal static T DeserializeJsonResponse<T>(string content) =>
        DeserializeJsonResponse<T>(content, LlmJsonParserContracts.StrictSingleObjectV1);

    internal static T DeserializeStructuredOutputResponse<T>(string content) =>
        DeserializeProviderResponse<T>(
            content,
            LlmJsonParserContracts.StrictSingleObjectV1,
            structuredOutput: true);

    private static T DeserializeJsonResponse<T>(string content, string parserVersion)
    {
        EnsureSupportedParserVersion(parserVersion);
        return DeserializeSingleObject<T>(content, StrictJsonOptions);
    }

    private static T DeserializeProviderResponse<T>(
        string content,
        string parserVersion,
        bool structuredOutput)
    {
        EnsureSupportedParserVersion(parserVersion);
        if (!structuredOutput || !GetStructuredOutputContract(typeof(T)).UsesEnvelope)
            return DeserializeSingleObject<T>(content, StrictJsonOptions);

        return DeserializeSingleObject<StructuredOutputEnvelope<T>>(content, StrictJsonOptions).Result;
    }

    private static T DeserializeCanonicalResponse<T>(string content, string parserVersion)
    {
        EnsureSupportedParserVersion(parserVersion);
        return DeserializeSingleObject<T>(content, StrictJsonOptions);
    }

    private static T DeserializeSingleObject<T>(string content, JsonSerializerOptions serializerOptions)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new JsonException("模型响应必须是一个非空 JSON 对象。");

        using var document = JsonDocument.Parse(content, StrictDocumentOptions);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("模型响应必须且只能包含一个根 JSON 对象。");

        var value = document.RootElement.Deserialize<T>(serializerOptions);
        return value ?? throw new JsonException("模型返回了 JSON null。");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Strict)
        {
            AllowDuplicateProperties = false,
            // CanonicalJsonV1 sorts object keys, so a polymorphic "type" discriminator is not
            // guaranteed to be first. Raw responses are bounded before parsing, which keeps the
            // out-of-order metadata buffer within the configured durable payload boundary.
            AllowOutOfOrderMetadataProperties = true,
            AllowTrailingCommas = false,
            MaxDepth = 64,
            NumberHandling = JsonNumberHandling.Strict,
            PropertyNameCaseInsensitive = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new StrictProtocolEnumConverterFactory());
        return options;
    }

    private static JsonSerializerOptions CreateStructuredOutputSchemaJsonOptions()
    {
        var options = new JsonSerializerOptions(StrictJsonOptions);
        options.Converters.Clear();
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
        return options;
    }

    private sealed class StrictProtocolEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        {
            var converterType = typeof(StrictProtocolEnumConverter<>).MakeGenericType(typeToConvert);
            return (JsonConverter)Activator.CreateInstance(converterType)!;
        }
    }

    private sealed class StrictProtocolEnumConverter<TEnum> : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly IReadOnlyDictionary<TEnum, string> NamesByValue = BuildNamesByValue();
        private static readonly IReadOnlyDictionary<string, TEnum> ValuesByName =
            NamesByValue.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException($"{typeof(TEnum).Name} must be encoded as a string.");

            var protocolValue = reader.GetString()!;
            return ValuesByName.TryGetValue(protocolValue, out var value)
                ? value
                : throw new JsonException(
                    $"Unknown or non-canonical {typeof(TEnum).Name} protocol value '{protocolValue}'.");
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
            writer.WriteStringValue(GetProtocolValue(value));

        public override TEnum ReadAsPropertyName(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options) =>
            Read(ref reader, typeToConvert, options);

        public override void WriteAsPropertyName(
            Utf8JsonWriter writer,
            TEnum value,
            JsonSerializerOptions options) =>
            writer.WritePropertyName(GetProtocolValue(value));

        private static string GetProtocolValue(TEnum value) =>
            NamesByValue.TryGetValue(value, out var protocolValue)
                ? protocolValue
                : throw new JsonException(
                    $"Enum value '{value}' is not a declared fixed protocol value for {typeof(TEnum).Name}.");

        private static IReadOnlyDictionary<TEnum, string> BuildNamesByValue()
        {
            var namesByValue = new Dictionary<TEnum, string>();
            var valuesByName = new HashSet<string>(StringComparer.Ordinal);

            foreach (var field in typeof(TEnum).GetFields(
                         System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            {
                var value = (TEnum)field.GetValue(null)!;
                var protocolValue =
                    field.GetCustomAttributes(typeof(JsonStringEnumMemberNameAttribute), inherit: false)
                        .Cast<JsonStringEnumMemberNameAttribute>()
                        .SingleOrDefault()?.Name
                    ?? field.GetCustomAttributes(typeof(System.Runtime.Serialization.EnumMemberAttribute), inherit: false)
                        .Cast<System.Runtime.Serialization.EnumMemberAttribute>()
                        .SingleOrDefault()?.Value
                    ?? field.Name;

                if (!namesByValue.TryAdd(value, protocolValue))
                    throw new InvalidOperationException($"Enum {typeof(TEnum).Name} has duplicate numeric values.");
                if (!valuesByName.Add(protocolValue))
                    throw new InvalidOperationException(
                        $"Enum {typeof(TEnum).Name} has duplicate protocol value '{protocolValue}'.");
            }

            return namesByValue;
        }
    }

    private static bool IsSupportedParserVersion(string parserVersion) =>
        string.Equals(
            parserVersion,
            LlmJsonParserContracts.StrictSingleObjectV1,
            StringComparison.Ordinal);

    private static void EnsureSupportedParserVersion(string parserVersion)
    {
        if (!IsSupportedParserVersion(parserVersion))
            throw new NotSupportedException($"Unsupported LLM JSON parser contract '{parserVersion}'.");
    }
}
