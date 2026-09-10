using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.ActionJournal;
using CodingAgent.Application.Configuration;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;

namespace CodingAgent.Infrastructure.Execution;

public sealed class DurableCommandExecutor : IDurableCommandExecutor
{
    private const string CommandActionType = "process/command";
    private const string CommandObservationType = "command.result";
    private const string NodeType = "validation/command-sequence";
    private const string NodeHandlerVersion = "durable-command-node/v5";
    private const string ReceiptContract = "command-result-receipt/v2";
    private const short NodeSchemaVersion = 5;
    private const short CommandEnvironmentSchemaVersion = 2;
    private static readonly TimeSpan DefaultExternalCleanupTimeout = TimeSpan.FromSeconds(20);
    // Receipt v2 is a closed shape: a matching hash does not make missing or ambiguous fields evidence.
    private static readonly JsonSerializerOptions ReceiptJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly ICommandAuthorizationPolicy DefaultAuthorizationPolicy =
        new ConfiguredCommandAuthorizationPolicy(new AgentCommandAuthorizationOptions());

    private readonly IDurableOperationStore operationStore;
    private readonly IAgentExecutionLeaseAccessor leaseAccessor;
    private readonly ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider;
    private readonly ICommandHardPolicyEvaluator hardPolicyEvaluator;
    private readonly ICommandAuthorizationPolicy authorizationPolicy;
    private readonly IDurableCommandApprovalResolver approvalResolver;
    private readonly AgentWriterArtifactIdentity? toolArtifactIdentity;
    private readonly TimeSpan externalCleanupTimeout;
    private readonly DurableCleanupAdmissionGate cleanupAdmission;

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        AgentExecutionOptions executionOptions)
        : this(operationStore, leaseAccessor, executionOptions, new AgentOptions())
    { }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        AgentExecutionOptions executionOptions,
        AgentOptions agentOptions)
        : this(
            operationStore,
            leaseAccessor,
            new CommandExecutionEnvironmentFingerprintProvider(executionOptions, agentOptions),
            DefaultExternalCleanupTimeout,
            null)
    { }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        AgentExecutionOptions executionOptions,
        AgentOptions agentOptions,
        AgentWriterArtifactIdentity toolArtifactIdentity)
        : this(
            operationStore,
            leaseAccessor,
            new CommandExecutionEnvironmentFingerprintProvider(executionOptions, agentOptions),
            DefaultExternalCleanupTimeout,
            toolArtifactIdentity)
    { }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider)
        : this(
            operationStore,
            leaseAccessor,
            environmentFingerprintProvider,
            DefaultExternalCleanupTimeout,
            null)
    { }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        AgentWriterArtifactIdentity toolArtifactIdentity)
        : this(
            operationStore,
            leaseAccessor,
            environmentFingerprintProvider,
            DefaultExternalCleanupTimeout,
            toolArtifactIdentity)
    { }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        TimeSpan externalCleanupTimeout)
        : this(operationStore, leaseAccessor, environmentFingerprintProvider, externalCleanupTimeout, null)
    { }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        TimeSpan externalCleanupTimeout,
        AgentWriterArtifactIdentity? toolArtifactIdentity,
        DurableCleanupAdmissionGate? cleanupAdmission = null)
        : this(
            operationStore,
            leaseAccessor,
            environmentFingerprintProvider,
            externalCleanupTimeout,
            toolArtifactIdentity,
            CompatibilityCommandHardPolicyEvaluator.Instance,
            DefaultAuthorizationPolicy,
            FailClosedDurableCommandApprovalResolver.Instance,
            cleanupAdmission)
    {
    }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        AgentWriterArtifactIdentity? toolArtifactIdentity,
        ICommandHardPolicyEvaluator hardPolicyEvaluator,
        ICommandAuthorizationPolicy authorizationPolicy,
        IDurableCommandApprovalResolver approvalResolver)
        : this(
            operationStore,
            leaseAccessor,
            environmentFingerprintProvider,
            DefaultExternalCleanupTimeout,
            toolArtifactIdentity,
            hardPolicyEvaluator,
            authorizationPolicy,
            approvalResolver)
    {
    }

    internal DurableCommandExecutor(
        IDurableOperationStore operationStore,
        IAgentExecutionLeaseAccessor leaseAccessor,
        ICommandExecutionEnvironmentFingerprintProvider environmentFingerprintProvider,
        TimeSpan externalCleanupTimeout,
        AgentWriterArtifactIdentity? toolArtifactIdentity,
        ICommandHardPolicyEvaluator hardPolicyEvaluator,
        ICommandAuthorizationPolicy authorizationPolicy,
        IDurableCommandApprovalResolver approvalResolver,
        DurableCleanupAdmissionGate? cleanupAdmission = null)
    {
        this.operationStore = operationStore ?? throw new ArgumentNullException(nameof(operationStore));
        this.leaseAccessor = leaseAccessor ?? throw new ArgumentNullException(nameof(leaseAccessor));
        this.environmentFingerprintProvider = environmentFingerprintProvider ??
                                              throw new ArgumentNullException(nameof(environmentFingerprintProvider));
        this.hardPolicyEvaluator = hardPolicyEvaluator ?? throw new ArgumentNullException(nameof(hardPolicyEvaluator));
        this.authorizationPolicy = authorizationPolicy ?? throw new ArgumentNullException(nameof(authorizationPolicy));
        this.approvalResolver = approvalResolver ?? throw new ArgumentNullException(nameof(approvalResolver));
        if (externalCleanupTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(externalCleanupTimeout));
        if (toolArtifactIdentity is not null &&
            !AgentWriterArtifactIdentityProtocol.IsValid(toolArtifactIdentity))
        {
            throw new ArgumentException(
                "Command tool artifact identity is not current and canonical.",
                nameof(toolArtifactIdentity));
        }
        this.toolArtifactIdentity = toolArtifactIdentity;
        this.externalCleanupTimeout = externalCleanupTimeout;
        this.cleanupAdmission = cleanupAdmission ?? DurableCleanupAdmissionGate.Shared;
    }

    public async Task<CommandResult> ExecuteAsync(
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(dispatcher);

        var lease = leaseAccessor.Current;
        if (lease is null || !operationStore.IsDurable)
        {
            _ = ValidateRequest(request);
            return await dispatcher.DispatchAsync(string.Empty, cancellationToken);
        }

        ValidateLeaseIdentity(lease);
        cancellationToken.ThrowIfCancellationRequested();

        var hardPolicy = EvaluateHardPolicy(request.Command);
        if (hardPolicy.Disposition == CommandHardPolicyDisposition.Deny)
            throw new UnauthorizedAccessException("Durable command hard policy rejected the command.");
        var normalizedCommand = CreateImmutableCommandSnapshot(
            hardPolicy.NormalizedCommand ??
            throw new DurableOperationIntegrityException(
                "Command hard policy passed without a normalized command."));
        var normalizedRequest = request with { Command = normalizedCommand };
        var commandEnvironment = ValidateRequest(normalizedRequest);
        ValidateDurableContract(normalizedRequest);

        var authorizationPolicyEvaluation = EvaluateAuthorizationPolicy(normalizedCommand);
        if (authorizationPolicyEvaluation.Disposition == CommandAuthorizationDisposition.Deny)
            throw new UnauthorizedAccessException("Durable command authorization policy rejected the command.");

        var executionEnvironment = ComputeExecutionEnvironmentFingerprint(
            normalizedCommand,
            normalizedRequest.Context.WorkingDirectoryIdentity);
        var targetEnvironment = ComputeTargetEnvironmentFingerprint();
        var definition = CreateDefinition(
            lease,
            normalizedRequest,
            commandEnvironment,
            executionEnvironment,
            targetEnvironment);
        var snapshot = await operationStore.GetOrPrepareAsync(lease, definition, cancellationToken);
        ValidateSnapshotIdentity(snapshot, lease, definition);
        var externalIdentity = $"command://{snapshot.OperationId:N}";
        await ValidateExternalIdentityAsync(
            lease,
            snapshot,
            definition,
            externalIdentity,
            cancellationToken);

        var approvalRequirement = DurableCommandApprovalRequirement.NoApprovalRequired;
        if (authorizationPolicyEvaluation.Disposition == CommandAuthorizationDisposition.RequireApproval)
        {
            var binding = CreateApprovalBinding(
                normalizedRequest,
                commandEnvironment,
                definition,
                executionEnvironment,
                targetEnvironment,
                hardPolicy,
                authorizationPolicyEvaluation);
            var resolution = await ResolveApprovalAsync(
                lease,
                snapshot.OperationId,
                binding,
                cancellationToken);

            if (snapshot.Status != DurableOperationStatus.Prepared)
            {
                if (snapshot.Status is
                    DurableOperationStatus.Dispatched or
                    DurableOperationStatus.Observed or
                    DurableOperationStatus.Verified)
                {
                    ValidateApprovalRecoveryResolution(
                        resolution,
                        lease,
                        snapshot.OperationId,
                        binding);
                }

                return await ResumeApprovalGatedOperationAsync(
                    lease,
                    snapshot,
                    definition,
                    normalizedRequest,
                    dispatcher,
                    cancellationToken);
            }

            approvalRequirement = CreateApprovalRequirement(
                resolution,
                lease,
                snapshot.OperationId,
                binding);
        }

        switch (snapshot.Status)
        {
            case DurableOperationStatus.Verified:
                return await RestoreVerifiedResultAsync(snapshot, definition, normalizedRequest, dispatcher);
            case DurableOperationStatus.Observed:
                return await VerifyObservedAsync(
                    lease,
                    snapshot,
                    definition,
                    normalizedRequest,
                    dispatcher,
                    cancellationToken);
            case DurableOperationStatus.ManualRecovery:
                throw UnknownDispatch(snapshot);
            case DurableOperationStatus.Failed:
                throw TerminalFailure(snapshot);
            case DurableOperationStatus.Prepared:
            case DurableOperationStatus.Dispatched:
                break;
            default:
                throw new DurableOperationIntegrityException(
                    $"Command operation {snapshot.OperationId} has unsupported status {snapshot.Status}.");
        }

        var authorization = await operationStore.AuthorizeDispatchAsync(
            lease,
            snapshot.OperationId,
            externalIdentity,
            cancellationToken,
            approvalRequirement);
        snapshot = authorization.Snapshot;
        ValidateSnapshotIdentity(snapshot, lease, definition);
        await ValidateExternalIdentityAsync(
            lease,
            snapshot,
            definition,
            externalIdentity,
            cancellationToken);
        if (!authorization.DispatchGranted)
        {
            return await ResumeWithoutDispatchAsync(
                lease,
                authorization,
                definition,
                normalizedRequest,
                dispatcher,
                cancellationToken);
        }
        if (!authorization.DispatchOwnedByCurrentLease || snapshot.Status != DurableOperationStatus.Dispatched)
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} returned an invalid dispatch grant.");

        CommandResult result;
        try
        {
            result = await dispatcher.DispatchAsync(externalIdentity, cancellationToken);
        }
        catch (Exception ex)
        {
            return await ReconcileDispatchedAsync(
                lease,
                snapshot,
                definition,
                normalizedRequest,
                dispatcher,
                cancellationToken,
                ex);
        }

        return await ObserveAndVerifyAsync(
            lease,
            snapshot,
            definition,
            normalizedRequest,
            dispatcher,
            result,
            cancellationToken);
    }

    private CommandHardPolicyEvaluation EvaluateHardPolicy(ShellCommand command)
    {
        CommandHardPolicyEvaluation evaluation;
        try
        {
            evaluation = hardPolicyEvaluator.Evaluate(command) ??
                         throw new DurableOperationIntegrityException(
                             "Command hard policy returned no evaluation.");
        }
        catch
        {
            throw new DurableOperationIntegrityException(
                "Command hard policy evaluation failed closed.");
        }

        if (!Enum.IsDefined(evaluation.Disposition) ||
            evaluation.PolicySchemaVersion <= 0 ||
            !CommandPolicyEvaluationContract.IsCanonicalPolicySha256(evaluation.PolicySha256) ||
            !CommandPolicyEvaluationContract.IsCanonicalReasonCode(evaluation.ReasonCode) ||
            evaluation.Disposition == CommandHardPolicyDisposition.Pass && evaluation.NormalizedCommand is null ||
            evaluation.Disposition == CommandHardPolicyDisposition.Deny && evaluation.NormalizedCommand is not null)
        {
            throw new DurableOperationIntegrityException(
                "Command hard policy returned a non-canonical evaluation.");
        }

        return evaluation;
    }

    private CommandAuthorizationEvaluation EvaluateAuthorizationPolicy(ShellCommand normalizedCommand)
    {
        CommandAuthorizationEvaluation evaluation;
        try
        {
            evaluation = authorizationPolicy.Evaluate(normalizedCommand) ??
                         throw new DurableOperationIntegrityException(
                             "Command authorization policy returned no evaluation.");
        }
        catch
        {
            throw new DurableOperationIntegrityException(
                "Command authorization policy evaluation failed closed.");
        }

        if (!Enum.IsDefined(evaluation.Disposition) ||
            evaluation.PolicySchemaVersion <= 0 ||
            !CommandPolicyEvaluationContract.IsCanonicalPolicySha256(evaluation.PolicySha256) ||
            !CommandPolicyEvaluationContract.IsCanonicalReasonCode(evaluation.ReasonCode))
        {
            throw new DurableOperationIntegrityException(
                "Command authorization policy returned a non-canonical evaluation.");
        }

        return evaluation;
    }

    private async Task<DurableCommandApprovalResolution> ResolveApprovalAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding binding,
        CancellationToken cancellationToken)
    {
        DurableCommandApprovalResolution resolution;
        try
        {
            resolution = await approvalResolver.ResolveAsync(
                lease,
                operationId,
                binding,
                cancellationToken) ??
                         throw new DurableOperationIntegrityException(
                             "Command approval resolver returned no resolution.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DurableOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new DurableOperationIntegrityException(
                "Command approval resolution failed closed.",
                exception);
        }

        if (!Enum.IsDefined(resolution.Status) ||
            resolution.Status == DurableCommandApprovalResolutionStatus.Granted && resolution.Proof is null ||
            resolution.Status != DurableCommandApprovalResolutionStatus.Granted && resolution.Proof is not null)
        {
            throw new DurableOperationIntegrityException(
                "Command approval resolver returned an invalid resolution shape.");
        }
        if (resolution.Proof is not null && resolution.Proof.Binding != binding)
        {
            throw new DurableOperationIntegrityException(
                "Command approval resolver returned a proof for a conflicting exact binding.");
        }

        return resolution;
    }

    private static DurableCommandApprovalRequirement CreateApprovalRequirement(
        DurableCommandApprovalResolution resolution,
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding binding) =>
        resolution.Status switch
        {
            DurableCommandApprovalResolutionStatus.Missing or
                DurableCommandApprovalResolutionStatus.Pending =>
                throw new DurableCommandApprovalWaitException(
                    resolution.Status,
                    lease,
                    operationId,
                    binding),
            DurableCommandApprovalResolutionStatus.Denied or
                DurableCommandApprovalResolutionStatus.Expired =>
                throw new DurableCommandApprovalRejectedException(
                    resolution.Status,
                    operationId,
                    binding),
            DurableCommandApprovalResolutionStatus.Consumed =>
                throw new DurableOperationIntegrityException(
                    "A prepared command operation cannot own an already-consumed approval capability."),
            DurableCommandApprovalResolutionStatus.Granted =>
                DurableCommandApprovalRequirement.Required(
                    resolution.Proof ?? throw new DurableOperationIntegrityException(
                        "Granted command approval resolution did not contain a proof.")),
            _ => throw new DurableOperationIntegrityException(
                "Command approval resolver returned an unsupported status.")
        };

    private static void ValidateApprovalRecoveryResolution(
        DurableCommandApprovalResolution resolution,
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding binding)
    {
        switch (resolution.Status)
        {
            case DurableCommandApprovalResolutionStatus.Consumed:
                return;
            case DurableCommandApprovalResolutionStatus.Missing:
            case DurableCommandApprovalResolutionStatus.Pending:
                throw new DurableCommandApprovalWaitException(
                    resolution.Status,
                    lease,
                    operationId,
                    binding);
            case DurableCommandApprovalResolutionStatus.Denied:
            case DurableCommandApprovalResolutionStatus.Expired:
                throw new DurableCommandApprovalRejectedException(
                    resolution.Status,
                    operationId,
                    binding);
            case DurableCommandApprovalResolutionStatus.Granted:
                throw new DurableOperationIntegrityException(
                    "A dispatched command operation cannot own an unconsumed approval capability.");
            default:
                throw new DurableOperationIntegrityException(
                    "Command approval resolver returned an unsupported recovery status.");
        }
    }

    private async Task<CommandResult> ResumeApprovalGatedOperationAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        return snapshot.Status switch
        {
            DurableOperationStatus.Verified =>
                await RestoreVerifiedResultAsync(snapshot, definition, request, dispatcher),
            DurableOperationStatus.Observed =>
                await VerifyObservedAsync(
                    lease,
                    snapshot,
                    definition,
                    request,
                    dispatcher,
                    cancellationToken),
            DurableOperationStatus.Dispatched =>
                await ReconcileDispatchedAsync(
                    lease,
                    snapshot,
                    definition,
                    request,
                    dispatcher,
                    cancellationToken),
            DurableOperationStatus.ManualRecovery => throw UnknownDispatch(snapshot),
            DurableOperationStatus.Failed => throw TerminalFailure(snapshot),
            DurableOperationStatus.Prepared => throw new DurableOperationIntegrityException(
                "Prepared approval-gated command operation bypassed approval resolution."),
            _ => throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} has unsupported recovery status {snapshot.Status}.")
        };
    }

    private DurableCommandApprovalBinding CreateApprovalBinding(
        DurableCommandRequest request,
        IReadOnlyList<CommandEnvironmentEntry> commandEnvironment,
        DurableOperationDefinition definition,
        CommandExecutionEnvironmentFingerprint executionEnvironment,
        CommandTargetEnvironmentFingerprint targetEnvironment,
        CommandHardPolicyEvaluation hardPolicy,
        CommandAuthorizationEvaluation authorization)
    {
        var artifactIdentity = toolArtifactIdentity ??
                               throw new DurableOperationIntegrityException(
                                   "Durable command approval requires an exact tool artifact identity.");
        var commandFingerprint = ComputeSha256(CanonicalJsonV1.Serialize(
            new CommandApprovalFingerprint(
                DurableCommandApprovalFlowContractProtocol.CommandFingerprintSchemaVersion,
                NormalizeComponent(request.Context.NodeKey, nameof(request.Context.NodeKey)),
                NormalizeComponent(request.Context.ActionKey, nameof(request.Context.ActionKey)),
                NormalizeComponent(
                    request.Context.WorkingDirectoryIdentity,
                    nameof(request.Context.WorkingDirectoryIdentity)),
                ComputeCanonicalPathSha256(request.Command.WorkingDirectory),
                request.Context.WorkspaceId!.Value,
                request.Context.WorkspaceGeneration!.Value,
                NormalizeComponent(request.Command.FileName, nameof(request.Command.FileName)),
                request.Command.Arguments.ToArray(),
                request.Command.Timeout?.Ticks,
                request.Command.ClearInheritedEnvironment,
                CommandEnvironmentSchemaVersion,
                commandEnvironment,
                request.ReplayClass,
                NormalizeComponent(request.HandlerVersion, nameof(request.HandlerVersion)),
                request.OperationSchemaVersion,
                request.ReceiptSchemaVersion)));

        return new DurableCommandApprovalBinding(
            DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion,
            DurableCommandApprovalFlowContractProtocol.CommandFingerprintSchemaVersion,
            commandFingerprint,
            DurableCommandApprovalFlowContractProtocol.WorkspaceFingerprintSchemaVersion,
            request.WorkspaceFingerprint.ToLowerInvariant(),
            hardPolicy.PolicySchemaVersion,
            hardPolicy.PolicySha256,
            authorization.PolicySchemaVersion,
            authorization.PolicySha256,
            executionEnvironment.SchemaVersion,
            executionEnvironment.Sha256,
            targetEnvironment.SchemaVersion,
            targetEnvironment.Sha256,
            artifactIdentity.SchemaVersion,
            artifactIdentity.Sha256,
            definition.InputHash.ToLowerInvariant());
    }

    private async Task<CommandResult> ResumeWithoutDispatchAsync(
        AgentJournalExecutionLease lease,
        DurableDispatchAuthorization authorization,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        var snapshot = authorization.Snapshot;
        switch (snapshot.Status)
        {
            case DurableOperationStatus.Verified:
                return await RestoreVerifiedResultAsync(snapshot, definition, request, dispatcher);
            case DurableOperationStatus.Observed:
                return await VerifyObservedAsync(
                    lease,
                    snapshot,
                    definition,
                    request,
                    dispatcher,
                    cancellationToken);
            case DurableOperationStatus.Dispatched when authorization.DispatchOwnedByCurrentLease:
                return await WaitForCurrentDispatchAsync(
                    lease,
                    definition,
                    request,
                    dispatcher,
                    cancellationToken);
            case DurableOperationStatus.Dispatched:
                return await ReconcileDispatchedAsync(
                    lease,
                    snapshot,
                    definition,
                    request,
                    dispatcher,
                    cancellationToken);
            case DurableOperationStatus.ManualRecovery:
                throw UnknownDispatch(snapshot);
            case DurableOperationStatus.Failed:
                throw TerminalFailure(snapshot);
            default:
                throw new DurableOperationIntegrityException(
                    $"Command operation {snapshot.OperationId} denied dispatch authorization from unsupported status {snapshot.Status}.");
        }
    }

    private async Task<CommandResult> WaitForCurrentDispatchAsync(
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        var pollDelayMilliseconds = 25;
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(pollDelayMilliseconds), cancellationToken);
            var snapshot = await operationStore.GetOrPrepareAsync(lease, definition, cancellationToken);
            ValidateSnapshotIdentity(snapshot, lease, definition);
            switch (snapshot.Status)
            {
                case DurableOperationStatus.Dispatched:
                    pollDelayMilliseconds = Math.Min(pollDelayMilliseconds * 2, 1_000);
                    continue;
                case DurableOperationStatus.Verified:
                    return await RestoreVerifiedResultAsync(snapshot, definition, request, dispatcher);
                case DurableOperationStatus.Observed:
                    return await VerifyObservedAsync(
                        lease,
                        snapshot,
                        definition,
                        request,
                        dispatcher,
                        cancellationToken);
                case DurableOperationStatus.ManualRecovery:
                    throw UnknownDispatch(snapshot);
                case DurableOperationStatus.Failed:
                    throw TerminalFailure(snapshot);
                default:
                    throw new DurableOperationIntegrityException(
                        $"Command operation {snapshot.OperationId} regressed to {snapshot.Status} while waiting for the authorized dispatcher.");
            }
        }
    }

    private async Task<CommandResult> ReconcileDispatchedAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken,
        Exception? dispatchException = null)
    {
        var externalIdentity = $"command://{snapshot.OperationId:N}";
        await ValidateExternalIdentityAsync(
            lease,
            snapshot,
            definition,
            externalIdentity,
            cancellationToken);
        var pollDelayMilliseconds = 100;
        var unavailableAttempts = 0;
        while (true)
        {
            CommandDispatchReconciliation reconciliation;
            var reconciliationStarted = Stopwatch.GetTimestamp();
            try
            {
                reconciliation = await dispatcher.ReconcileAsync(externalIdentity, cancellationToken) ??
                                 throw new InvalidOperationException("Command dispatcher returned no reconciliation result.");
            }
            catch (OperationCanceledException)
            {
                RecordReconciliation(reconciliationStarted, "unavailable");
                throw;
            }
            catch (Exception ex)
            {
                RecordReconciliation(reconciliationStarted, "unavailable");
                reconciliation = new CommandDispatchReconciliation
                {
                    Status = CommandDispatchReconciliationStatus.Unavailable,
                    ErrorCode = "reconciliation-threw"
                };
                dispatchException ??= ex;
                reconciliationStarted = 0;
            }

            try
            {
                ValidateReconciliation(reconciliation);
            }
            catch (DurableOperationIntegrityException ex)
            {
                if (reconciliationStarted != 0)
                    RecordReconciliation(reconciliationStarted, "invalid");
                await TryMarkUnknownAsync(
                    lease,
                    snapshot.OperationId,
                    "reconciliation-payload-invalid",
                    cancellationToken);
                throw new DurableOperationUnknownDispatchException(
                    $"Command operation {snapshot.OperationId} received invalid external reconciliation evidence and requires manual recovery.",
                    ex);
            }

            if (reconciliationStarted != 0)
                RecordReconciliation(reconciliationStarted, ReconciliationOutcome(reconciliation.Status));

            switch (reconciliation.Status)
            {
                case CommandDispatchReconciliationStatus.Completed:
                    return await ObserveAndVerifyAsync(
                        lease,
                        snapshot,
                        definition,
                        request,
                        dispatcher,
                        reconciliation.Result!,
                        cancellationToken);
                case CommandDispatchReconciliationStatus.Running:
                    unavailableAttempts = 0;
                    await Task.Delay(TimeSpan.FromMilliseconds(pollDelayMilliseconds), cancellationToken);
                    pollDelayMilliseconds = Math.Min(pollDelayMilliseconds * 2, 1_000);
                    continue;
                case CommandDispatchReconciliationStatus.Unavailable when unavailableAttempts++ < 2:
                    await Task.Delay(TimeSpan.FromMilliseconds(pollDelayMilliseconds), cancellationToken);
                    pollDelayMilliseconds = Math.Min(pollDelayMilliseconds * 2, 1_000);
                    continue;
                case CommandDispatchReconciliationStatus.Unsupported:
                case CommandDispatchReconciliationStatus.NotFound:
                case CommandDispatchReconciliationStatus.IdentityConflict:
                case CommandDispatchReconciliationStatus.Unavailable:
                    var errorCode = NormalizeReconciliationErrorCode(reconciliation);
                    var manualRecovery = await operationStore.MarkManualRecoveryAsync(
                        lease,
                        snapshot.OperationId,
                        "unknown_dispatch",
                        errorCode,
                        cancellationToken);
                    ValidateSnapshotIdentity(manualRecovery, lease, definition);
                    if (manualRecovery.Status != DurableOperationStatus.ManualRecovery)
                        throw new DurableOperationIntegrityException(
                            $"Command operation {snapshot.OperationId} did not enter ManualRecovery after external reconciliation failed closed.");
                    throw new DurableOperationUnknownDispatchException(
                        $"Command operation {snapshot.OperationId} could not reconcile its authorized external execution ({errorCode}) and requires manual recovery.",
                        dispatchException);
                default:
                    throw new DurableOperationIntegrityException(
                        $"Command operation {snapshot.OperationId} returned unsupported reconciliation status {reconciliation.Status}.");
            }
        }
    }

    private async Task<CommandResult> ObserveAndVerifyAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CommandResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            CommandArgumentPolicy.EnsureValid(request.Command.Arguments, "request.Command.Arguments");
            if (result is not null)
                CommandArgumentPolicy.EnsureFormattedValid(result.Arguments, "result.Arguments");
        }
        catch (ArgumentException ex)
        {
            await TryMarkUnknownAsync(
                lease,
                snapshot.OperationId,
                "command_arguments_policy_rejected",
                cancellationToken);
            throw new DurableOperationUnknownDispatchException(
                $"Command operation {snapshot.OperationId} completed, but its command arguments violated the durable production boundary and require manual recovery.",
                ex);
        }

        string receiptJson;
        try
        {
            var receipt = CommandResultReceiptV2.Create(
                definition,
                request,
                result ?? throw new InvalidOperationException("Command dispatcher returned no result."));
            receiptJson = CanonicalJsonV1.Serialize(receipt);
        }
        catch (Exception ex)
        {
            await TryMarkUnknownAsync(lease, snapshot.OperationId, "receipt_serialization_failed", cancellationToken);
            throw new DurableOperationUnknownDispatchException(
                $"Command operation {snapshot.OperationId} completed, but its result could not be serialized durably.", ex);
        }
        if (receiptJson.Length > DurableOperationPayloadLimits.MaximumReceiptCharacters)
        {
            await TryMarkUnknownAsync(lease, snapshot.OperationId, "command_result_too_large", cancellationToken);
            throw new DurableOperationUnknownDispatchException(
                $"Command operation {snapshot.OperationId} produced a receipt larger than " +
                $"{DurableOperationPayloadLimits.MaximumReceiptCharacters:N0} characters and requires manual recovery.");
        }

        var receiptHash = ComputeSha256(receiptJson);
        try
        {
            snapshot = await operationStore.ObserveAsync(
                lease,
                snapshot.OperationId,
                CommandObservationType,
                receiptJson,
                receiptHash,
                request.ReceiptSchemaVersion,
                cancellationToken);
        }
        catch (Exception ex)
        {
            throw new DurableOperationUnknownDispatchException(
                $"Command operation {snapshot.OperationId} completed, but its result checkpoint failed; automatic redispatch is forbidden.", ex);
        }

        ValidateSnapshotIdentity(snapshot, lease, definition);
        return await VerifyObservedAsync(
            lease,
            snapshot,
            definition,
            request,
            dispatcher,
            cancellationToken);
    }

    private static DurableOperationUnknownDispatchException UnknownDispatch(DurableOperationSnapshot snapshot) =>
        new($"Command operation {snapshot.OperationId} is in manual recovery ({snapshot.ErrorCode ?? "unknown"}).");

    private static DurableOperationException TerminalFailure(DurableOperationSnapshot snapshot) =>
        new($"Command operation {snapshot.OperationId} is terminally failed ({snapshot.ErrorCode ?? "unknown"}).");

    private async Task<CommandResult> VerifyObservedAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken)
    {
        var result = RestoreReceipt(snapshot, definition, request);
        var verified = await operationStore.VerifyAsync(
            lease,
            snapshot.OperationId,
            snapshot.ReceiptHash!,
            cancellationToken);
        ValidateSnapshotIdentity(verified, lease, definition);
        if (verified.Status != DurableOperationStatus.Verified)
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} did not enter Verified after receipt verification.");
        await TryCleanupAsync(dispatcher, verified.ExternalIdentity);
        return result;
    }

    private async Task<CommandResult> RestoreVerifiedResultAsync(
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher)
    {
        var result = RestoreReceipt(snapshot, definition, request);
        await TryCleanupAsync(dispatcher, snapshot.ExternalIdentity);
        return result;
    }

    private static CommandResult RestoreReceipt(
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        DurableCommandRequest request)
    {
        if (string.IsNullOrEmpty(snapshot.ReceiptJson) || string.IsNullOrEmpty(snapshot.ReceiptHash) ||
            snapshot.ReceiptSchemaVersion is null)
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} is {snapshot.Status} without a durable receipt.");
        if (snapshot.ReceiptJson.Length > DurableOperationPayloadLimits.MaximumReceiptCharacters)
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} contains an oversized durable receipt.");

        var actualHash = ComputeSha256(snapshot.ReceiptJson);
        if (!IsSha256(snapshot.ReceiptHash) ||
            !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash),
                Convert.FromHexString(snapshot.ReceiptHash)))
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} receipt hash does not match its payload.");

        CommandResultReceiptV2 receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<CommandResultReceiptV2>(
                snapshot.ReceiptJson,
                ReceiptJsonOptions)
                ?? throw new JsonException("Receipt JSON was null.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} receipt could not be parsed.", ex);
        }

        if (!CommandArgumentPolicy.TryValidateFormatted(receipt.Arguments, out var argumentPolicyError))
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} receipt arguments violate the durable production boundary: " +
                argumentPolicyError);

        if (snapshot.ReceiptSchemaVersion != request.ReceiptSchemaVersion ||
            receipt.SchemaVersion != request.ReceiptSchemaVersion ||
            receipt.OperationId != definition.OperationId ||
            !string.Equals(receipt.InputHash, definition.InputHash, StringComparison.OrdinalIgnoreCase) ||
            receipt.WorkspaceId != request.Context.WorkspaceId ||
            receipt.WorkspaceGeneration != request.Context.WorkspaceGeneration)
            throw new DurableOperationIntegrityException(
                $"Command operation {snapshot.OperationId} receipt identity or schema does not match the frozen command contract.");

        return receipt.ToCommandResult();
    }

    private async Task ValidateExternalIdentityAsync(
        AgentJournalExecutionLease lease,
        DurableOperationSnapshot snapshot,
        DurableOperationDefinition definition,
        string expectedExternalIdentity,
        CancellationToken cancellationToken)
    {
        if (snapshot.Status == DurableOperationStatus.Prepared ||
            string.Equals(snapshot.ExternalIdentity, expectedExternalIdentity, StringComparison.Ordinal))
            return;

        if (snapshot.Status == DurableOperationStatus.Dispatched)
        {
            var manualRecovery = await operationStore.MarkManualRecoveryAsync(
                lease,
                snapshot.OperationId,
                "unknown_dispatch",
                "external-identity-mismatch",
                cancellationToken);
            ValidateSnapshotIdentity(manualRecovery, lease, definition);
            if (manualRecovery.Status != DurableOperationStatus.ManualRecovery)
                throw new DurableOperationIntegrityException(
                    $"Command operation {snapshot.OperationId} did not enter ManualRecovery after external identity drift.");
        }

        throw new DurableOperationIntegrityException(
            $"Command operation {snapshot.OperationId} external identity does not match its deterministic operation identity.");
    }

    private static void ValidateReconciliation(CommandDispatchReconciliation reconciliation)
    {
        if (!Enum.IsDefined(reconciliation.Status))
            throw new DurableOperationIntegrityException("Command dispatcher returned an unknown reconciliation status.");
        if (reconciliation.Status == CommandDispatchReconciliationStatus.Completed)
        {
            if (reconciliation.Result is null)
                throw new DurableOperationIntegrityException("Completed command reconciliation omitted its result.");
            if (!Enum.IsDefined(reconciliation.Result.Status))
                throw new DurableOperationIntegrityException("Command reconciliation returned an invalid command status.");
        }
        else if (reconciliation.Result is not null)
        {
            throw new DurableOperationIntegrityException(
                "Non-completed command reconciliation unexpectedly included a command result.");
        }
    }

    private static string ReconciliationOutcome(CommandDispatchReconciliationStatus status) => status switch
    {
        CommandDispatchReconciliationStatus.Completed => "completed",
        CommandDispatchReconciliationStatus.Running => "running",
        CommandDispatchReconciliationStatus.NotFound => "not_found",
        CommandDispatchReconciliationStatus.Unsupported => "unsupported",
        CommandDispatchReconciliationStatus.IdentityConflict => "identity_conflict",
        CommandDispatchReconciliationStatus.Unavailable => "unavailable",
        _ => "invalid"
    };

    private static void RecordReconciliation(long startedTimestamp, string outcome) =>
        AgentDiagnostics.TryRecordCommandReconciliation(
            outcome,
            Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);

    private static string NormalizeReconciliationErrorCode(CommandDispatchReconciliation reconciliation)
    {
        var candidate = reconciliation.ErrorCode?.Trim().ToLowerInvariant();
        if (candidate is { Length: > 0 and <= 128 } &&
            candidate.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            return candidate;
        return reconciliation.Status switch
        {
            CommandDispatchReconciliationStatus.Unsupported => "reconciliation-unsupported",
            CommandDispatchReconciliationStatus.NotFound => "external-execution-not-found",
            CommandDispatchReconciliationStatus.IdentityConflict => "external-identity-conflict",
            CommandDispatchReconciliationStatus.Unavailable => "reconciliation-unavailable",
            _ => "reconciliation-invalid"
        };
    }

    private Task TryCleanupAsync(
        IDurableCommandDispatcher dispatcher,
        string? externalIdentity)
    {
        // Cleanup may outlive the verified receipt; do not flow request scopes or execution leases.
        // Restore flow synchronously; AsyncFlowControl must never cross an await.
        if (ExecutionContext.IsFlowSuppressed()) return TryCleanupCoreAsync(dispatcher, externalIdentity);
        using (ExecutionContext.SuppressFlow())
            return TryCleanupCoreAsync(dispatcher, externalIdentity);
    }

    private async Task TryCleanupCoreAsync(
        IDurableCommandDispatcher dispatcher,
        string? externalIdentity)
    {
        if (string.IsNullOrWhiteSpace(externalIdentity)) return;

        // Reserve before scheduling or allocating cleanup state; saturation never changes a verified receipt.
        using var admission = cleanupAdmission.TryAcquire();
        if (admission is null)
        {
            RecordExternalCleanup("failure");
            return;
        }

        // Cleanup and cancellation callbacks may outlive the logical deadline; neither owns early disposal.
        var timeout = new CancellationTokenSource();
        Task cleanupTask;
        try
        {
            cleanupTask = Task.Run(
                () => dispatcher.CleanupAsync(externalIdentity, timeout.Token),
                CancellationToken.None);
        }
        catch (Exception)
        {
            timeout.Dispose();
            RecordExternalCleanup("failure");
            return;
        }

        using var deadline = new CancellationTokenSource();
        var cancellationTask = Task.CompletedTask;
        try
        {
            var deadlineTask = Task.Delay(externalCleanupTimeout, deadline.Token);
            var completed = await Task.WhenAny(cleanupTask, deadlineTask);
            if (completed != cleanupTask)
            {
                cancellationTask = timeout.CancelAsync();
                RecordExternalCleanup("timeout");
                return;
            }

            await cleanupTask;
            RecordExternalCleanup("completed");
        }
        catch (Exception)
        {
            RecordExternalCleanup("failure");
            // The verified command receipt is authoritative. Workspace sandbox cleanup remains the
            // durable fallback for an orphaned container, so cleanup failure must not redispatch it.
        }
        finally
        {
            deadline.Cancel();
            _ = ObserveExternalCleanupSettlementAndDisposeAsync(
                timeout, cleanupTask, cancellationTask, admission.TransferToSettlement());
        }
    }

    private static async Task ObserveExternalCleanupSettlementAndDisposeAsync(
        CancellationTokenSource timeout,
        Task cleanupTask,
        Task cancellationTask,
        DurableCleanupAdmissionGate.Lease admission)
    {
        try
        {
            await Task.WhenAll(cleanupTask, cancellationTask).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Late backend/callback faults are observed; they cannot replace the verified receipt.
        }
        finally
        {
            try { timeout.Dispose(); }
            finally { admission.Dispose(); }
        }
    }

    private static void RecordExternalCleanup(string outcome) =>
        AgentDiagnostics.TryRecordCommandExternalCleanup(outcome);

    private async Task TryMarkUnknownAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string errorCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await operationStore.MarkManualRecoveryAsync(
                lease,
                operationId,
                "unknown_dispatch",
                errorCode,
                cancellationToken.IsCancellationRequested ? CancellationToken.None : cancellationToken);
        }
        catch
        {
            // The original unknown-dispatch exception is more actionable. A subsequent recovery will
            // see Dispatched and perform the same fail-closed ManualRecovery transition.
        }
    }

    private static void ValidateLeaseIdentity(AgentJournalExecutionLease lease)
    {
        var expectedRunAttemptId = OperationIdentity.CreateRunAttemptId(lease.JobId, lease.AttemptNo);
        var expectedRunId = OperationIdentity.CreateRunId(lease.JobId, lease.AttemptNo);
        if (lease.RunAttemptId != expectedRunAttemptId || lease.RunId != expectedRunId)
            throw new DurableOperationIntegrityException(
                $"Durable command lease identity does not match job {lease.JobId} attempt {lease.AttemptNo}.");
    }

    private static void ValidateSnapshotIdentity(
        DurableOperationSnapshot snapshot,
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.OperationId != definition.OperationId ||
            snapshot.RunAttemptId != lease.RunAttemptId ||
            snapshot.NodeExecutionId != definition.NodeExecutionId ||
            !string.Equals(snapshot.NodeKey, definition.NodeKey, StringComparison.Ordinal) ||
            !string.Equals(snapshot.ActionKey, definition.ActionKey, StringComparison.Ordinal) ||
            !string.Equals(snapshot.InputHash, definition.InputHash, StringComparison.OrdinalIgnoreCase))
            throw new DurableOperationIntegrityException(
                $"Command operation {definition.OperationId} was loaded with a conflicting logical identity.");

        if (snapshot.ReplayClass != definition.ReplayClass)
            throw new DurableOperationDeterminismException(
                $"Command operation {definition.OperationId} replay policy changed after preparation.");
        if (snapshot.DispatchCount is < 0 or > 1)
            throw new DurableOperationIntegrityException(
                $"Command operation {definition.OperationId} contains invalid dispatch count {snapshot.DispatchCount}.");
    }
    private CommandExecutionEnvironmentFingerprint ComputeExecutionEnvironmentFingerprint(
        ShellCommand command,
        string workingDirectoryIdentity)
    {
        CommandExecutionEnvironmentFingerprint fingerprint;
        try
        {
            fingerprint = environmentFingerprintProvider.Compute(
                command,
                workingDirectoryIdentity) ??
                          throw new DurableOperationIntegrityException(
                              "Command execution environment fingerprint provider returned no result.");
        }
        catch (DurableOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DurableOperationIntegrityException(
                "Command execution environment fingerprint computation failed closed.", ex);
        }

        if (fingerprint.SchemaVersion != CommandExecutionEnvironmentFingerprintLimits.CurrentSchemaVersion)
            throw new DurableOperationIntegrityException(
                $"Command execution environment fingerprint schema {fingerprint.SchemaVersion} is unsupported.");
        if (fingerprint.Backend is not ("host" or "docker"))
            throw new DurableOperationIntegrityException(
                "Command execution environment fingerprint contains an invalid backend.");
        if (fingerprint.Sha256 is null || !IsSha256(fingerprint.Sha256))
            throw new DurableOperationIntegrityException(
                "Command execution environment fingerprint contains an invalid SHA-256 digest.");
        return fingerprint with { Sha256 = fingerprint.Sha256.ToLowerInvariant() };
    }

    private CommandTargetEnvironmentFingerprint ComputeTargetEnvironmentFingerprint()
    {
        CommandTargetEnvironmentFingerprint fingerprint;
        try
        {
            fingerprint = environmentFingerprintProvider.ComputeTarget() ??
                          throw new DurableOperationIntegrityException(
                              "Command target environment fingerprint provider returned no result.");
        }
        catch (DurableOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new DurableOperationIntegrityException(
                "Command target environment fingerprint computation failed closed.",
                exception);
        }

        if (!CommandTargetEnvironmentContractProtocol.IsCurrent(fingerprint))
            throw new DurableOperationIntegrityException(
                "Command target environment fingerprint is not current and canonical.");
        return fingerprint;
    }
    private DurableOperationDefinition CreateDefinition(
        AgentJournalExecutionLease lease,
        DurableCommandRequest request,
        IReadOnlyList<CommandEnvironmentEntry> commandEnvironment,
        CommandExecutionEnvironmentFingerprint executionEnvironment,
        CommandTargetEnvironmentFingerprint targetEnvironment)
    {
        var node = OperationIdentity.CreateNode(
            OperationIdentity.CreateRunAttempt(lease.JobId, lease.AttemptNo),
            request.Context.NodeKey);
        var workingDirectoryIdentity = NormalizeComponent(
            request.Context.WorkingDirectoryIdentity,
            nameof(request.Context.WorkingDirectoryIdentity));
        var workspaceId = request.Context.WorkspaceId!.Value;
        var workspaceGeneration = request.Context.WorkspaceGeneration!.Value;
        var environmentFingerprint = new CommandEnvironmentFingerprint(
            request.WorkspaceFingerprint.ToLowerInvariant(),
            workspaceId,
            workspaceGeneration,
            executionEnvironment.SchemaVersion,
            executionEnvironment.Backend,
            executionEnvironment.Sha256);

        var envelope = new OperationInputEnvelope(
            CommandActionType,
            request.HandlerVersion,
            new CommandSemanticInput(
                request.Command.FileName,
                request.Command.Arguments.ToArray(),
                workingDirectoryIdentity,
                workspaceId,
                workspaceGeneration,
                request.Command.Timeout?.Ticks,
                request.Command.ClearInheritedEnvironment,
                CommandEnvironmentSchemaVersion,
                commandEnvironment),
            environmentFingerprint,
            new CommandVerificationContract(ReceiptContract, request.ReceiptSchemaVersion));
        var prepared = OperationIdentity.CreateOperation(
            node,
            request.Context.ActionKey,
            envelope);

        var nodeInputHash = OperationIdentity.ComputeInputHash(new OperationInputEnvelope(
            NodeType,
            NodeHandlerVersion,
            new CommandNodeSemanticInput(
                node.NodeKey,
                workingDirectoryIdentity,
                workspaceId,
                workspaceGeneration),
            environmentFingerprint,
            new CommandVerificationContract(ReceiptContract, request.ReceiptSchemaVersion)));

        return new DurableOperationDefinition(
            prepared.OperationId,
            prepared.Node.NodeExecutionId,
            prepared.Node.NodeKey,
            nodeInputHash,
            NodeType,
            NodeHandlerVersion,
            NodeSchemaVersion,
            prepared.ActionKey,
            prepared.ActionType,
            request.ReplayClass,
            prepared.Input.InputHash,
            request.HandlerVersion,
            request.OperationSchemaVersion,
            request.ReceiptSchemaVersion,
            DurableCommandExecutionContractProtocol.Create(
                executionEnvironment,
                targetEnvironment,
                request.HandlerVersion,
                toolArtifactIdentity ?? throw new DurableOperationIntegrityException(
                    "Durable command execution requires an exact tool artifact identity.")));
    }
    private static ShellCommand CreateImmutableCommandSnapshot(ShellCommand command)
    {
        try
        {
            var arguments = Array.AsReadOnly(command.Arguments.ToArray());
            IReadOnlyDictionary<string, string?>? environment = null;
            if (command.EnvironmentVariables is not null)
            {
                environment = new ReadOnlyDictionary<string, string?>(
                    command.EnvironmentVariables.ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value,
                        StringComparer.Ordinal));
            }

            return command with
            {
                Arguments = arguments,
                EnvironmentVariables = environment
            };
        }
        catch
        {
            throw new DurableOperationIntegrityException(
                "Command hard policy returned an invalid normalized command snapshot.");
        }
    }

    private static IReadOnlyList<CommandEnvironmentEntry> ValidateRequest(DurableCommandRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Context);
        ArgumentNullException.ThrowIfNull(request.Command);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Command.FileName);
        CommandArgumentPolicy.EnsureValid(request.Command.Arguments, "request.Command.Arguments");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Command.WorkingDirectory);
        _ = NormalizeComponent(request.Context.NodeKey, nameof(request.Context.NodeKey));
        _ = NormalizeComponent(request.Context.ActionKey, nameof(request.Context.ActionKey));
        _ = NormalizeComponent(request.Context.WorkingDirectoryIdentity, nameof(request.Context.WorkingDirectoryIdentity));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspaceFingerprint);
        _ = NormalizeComponent(request.HandlerVersion, nameof(request.HandlerVersion));
        if (request.OperationSchemaVersion <= 0 || request.ReceiptSchemaVersion <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Command schema versions must be positive.");
        if (!Enum.IsDefined(request.ReplayClass))
            throw new ArgumentOutOfRangeException(nameof(request), "Command replay class is invalid.");
        ValidateSha256(request.WorkspaceFingerprint, nameof(request.WorkspaceFingerprint));
        return CreateCommandEnvironment(request.Command.EnvironmentVariables);
    }


    private static void ValidateDurableContract(DurableCommandRequest request)
    {
        if (!request.Context.HasWorkspaceIncarnation ||
            request.Context.WorkspaceId is not Guid workspaceId ||
            request.Context.WorkspaceGeneration is not Guid workspaceGeneration ||
            workspaceId == Guid.Empty || workspaceGeneration == Guid.Empty)
        {
            throw new DurableOperationIntegrityException(
                "Durable command execution requires a non-empty WorkspaceId and WorkspaceGeneration.");
        }

        if (request.OperationSchemaVersion != DurableCommandContractVersions.OperationSchemaVersion ||
            request.ReceiptSchemaVersion != DurableCommandContractVersions.ReceiptSchemaVersion)
        {
            throw new DurableOperationIntegrityException(
                $"Durable command contract requires operation schema " +
                $"{DurableCommandContractVersions.OperationSchemaVersion} and receipt schema " +
                $"{DurableCommandContractVersions.ReceiptSchemaVersion}.");
        }
    }

    private static IReadOnlyList<CommandEnvironmentEntry> CreateCommandEnvironment(
        IReadOnlyDictionary<string, string?>? variables)
    {
        if (variables is null || variables.Count == 0) return [];
        if (variables.Count > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentVariables)
            throw new DurableOperationIntegrityException(
                "Command contains too many environment variable overrides for durable execution.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<CommandEnvironmentEntry>(variables.Count);
        foreach (var pair in variables)
        {
            if (string.IsNullOrEmpty(pair.Key) ||
                pair.Key.Length > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentNameCharacters)
            {
                throw new DurableOperationIntegrityException(
                    "Command contains an invalid environment variable name.");
            }

            var name = pair.Key.Normalize(NormalizationForm.FormC);
            if (OperatingSystem.IsWindows()) name = name.ToUpperInvariant();
            if (name.Contains('=') || name.Contains('\0') || name.Contains('\r') || name.Contains('\n'))
                throw new DurableOperationIntegrityException(
                    "Command contains an invalid environment variable name.");
            if (!names.Add(name))
                throw new DurableOperationIntegrityException(
                    $"Command contains duplicate environment variable {name} after normalization.");

            if (pair.Value is { Length: > CommandExecutionEnvironmentFingerprintLimits.MaximumEnvironmentValueCharacters })
                throw new DurableOperationIntegrityException(
                    $"Command environment variable {name} exceeds the allowed length.");
            var valueHash = pair.Value is null ? null : ComputeSensitiveEnvironmentHash(pair.Value, name);
            entries.Add(new CommandEnvironmentEntry(name, pair.Value is not null, valueHash));
        }

        return entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
    }

    private static string ComputeSensitiveEnvironmentHash(string value, string name)
    {
        if (value.Contains('\0') || value.Contains('\r') || value.Contains('\n'))
            throw new DurableOperationIntegrityException(
                $"Command environment variable {name} contains forbidden control characters.");
        return ComputeSha256(value);
    }
    private static string NormalizeComponent(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Normalize(NormalizationForm.FormC)
            .Trim();
        if (normalized.Length == 0 || normalized.Contains('\0') || normalized.Contains('\n'))
            throw new ArgumentException("Identity components cannot be empty or contain NUL/line breaks.", parameterName);
        return normalized;
    }

    private static void ValidateSha256(string value, string parameterName)
    {
        if (!IsSha256(value))
            throw new ArgumentException("Value must be a 64-character SHA-256 hex digest.", parameterName);
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string ComputeCanonicalPathSha256(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value))
                .Replace('\\', '/')
                .Normalize(NormalizationForm.FormC);
            if (OperatingSystem.IsWindows()) normalized = normalized.ToLowerInvariant();
            return ComputeSha256(normalized);
        }
        catch (Exception exception) when (exception is
                   ArgumentException or
                   UnauthorizedAccessException or
                   IOException or
                   NotSupportedException)
        {
            throw new DurableOperationIntegrityException(
                "Normalized command working directory could not be canonically bound.");
        }
    }

    private sealed class CompatibilityCommandHardPolicyEvaluator : ICommandHardPolicyEvaluator
    {
        private const string PolicyIdentity = "command-hard-policy/compatibility-pre-normalized/v1";
        private static readonly string PolicySha256 =
            CommandPolicyEvaluationContract.ComputeStablePolicySha256(PolicyIdentity);

        public static CompatibilityCommandHardPolicyEvaluator Instance { get; } = new();

        private CompatibilityCommandHardPolicyEvaluator()
        {
        }

        public CommandHardPolicyEvaluation Evaluate(ShellCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            return new CommandHardPolicyEvaluation(
                CommandHardPolicyDisposition.Pass,
                command,
                CommandHardPolicyContract.CurrentSchemaVersion,
                CommandHardPolicyReasonCodes.Passed,
                null,
                PolicySha256);
        }
    }

    private sealed record CommandApprovalFingerprint(
        short SchemaVersion,
        string NodeKey,
        string ActionKey,
        string WorkingDirectoryIdentity,
        string WorkingDirectorySha256,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        string FileName,
        IReadOnlyList<string> Arguments,
        long? TimeoutTicks,
        bool ClearInheritedEnvironment,
        short EnvironmentSchemaVersion,
        IReadOnlyList<CommandEnvironmentEntry> Environment,
        DurableReplayClass ReplayClass,
        string HandlerVersion,
        short OperationSchemaVersion,
        short ReceiptSchemaVersion);

    private sealed record CommandSemanticInput(
        string FileName,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        long? TimeoutTicks,
        bool ClearInheritedEnvironment,
        short EnvironmentSchemaVersion,
        IReadOnlyList<CommandEnvironmentEntry> Environment);

    private sealed record CommandEnvironmentEntry(string Name, bool HasValue, string? ValueSha256);

    private sealed record CommandEnvironmentFingerprint(
        string WorkspaceSha256,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        short ExecutionEnvironmentSchemaVersion,
        string ExecutionBackend,
        string ExecutionEnvironmentSha256);

    private sealed record CommandVerificationContract(string ContractId, short SchemaVersion);
    private sealed record CommandNodeSemanticInput(
        string NodeKey,
        string WorkingDirectory,
        Guid WorkspaceId,
        Guid WorkspaceGeneration);

    private sealed record CommandResultReceiptV2(
        short SchemaVersion,
        Guid OperationId,
        string InputHash,
        Guid WorkspaceId,
        Guid WorkspaceGeneration,
        int Status,
        string FileName,
        string Arguments,
        int? ExitCode,
        string StandardOutput,
        string StandardError,
        long DurationTicks,
        int? TotalTests,
        int? PassedTests,
        int? FailedTests,
        int? SkippedTests)
    {
        public static CommandResultReceiptV2 Create(
            DurableOperationDefinition definition,
            DurableCommandRequest request,
            CommandResult result) =>
            new(
                request.ReceiptSchemaVersion,
                definition.OperationId,
                definition.InputHash,
                request.Context.WorkspaceId!.Value,
                request.Context.WorkspaceGeneration!.Value,
                (int)result.Status,
                result.FileName,
                result.Arguments,
                result.ExitCode,
                result.StandardOutput,
                result.StandardError,
                result.Duration.Ticks,
                result.TotalTests,
                result.PassedTests,
                result.FailedTests,
                result.SkippedTests);

        public CommandResult ToCommandResult()
        {
            if (!Enum.IsDefined(typeof(CommandExecutionStatus), Status))
                throw new DurableOperationIntegrityException($"Command receipt contains invalid status {Status}.");
            if (DurationTicks < 0)
                throw new DurableOperationIntegrityException("Command receipt contains a negative duration.");

            return new CommandResult
            {
                Status = (CommandExecutionStatus)Status,
                FileName = FileName,
                Arguments = Arguments,
                ExitCode = ExitCode,
                StandardOutput = StandardOutput,
                StandardError = StandardError,
                Duration = TimeSpan.FromTicks(DurationTicks),
                TotalTests = TotalTests,
                PassedTests = PassedTests,
                FailedTests = FailedTests,
                SkippedTests = SkippedTests
            };
        }
    }
}
