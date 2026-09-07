using System.Security.Cryptography;
using System.Text;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;

namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Stable logical identity supplied by deterministic workflow code for one physical side effect.
/// Child actions must be derived from stable input (for example a normalized test-project path or
/// relative-path digest), never from scheduling order, a random value, or a physical mount path.
/// </summary>
public sealed record DurableOperationContext
{
    public DurableOperationContext(
        string nodeKey,
        string actionKey,
        string workingDirectoryIdentity,
        Guid? workspaceId = null,
        Guid? workspaceGeneration = null)
    {
        if (workspaceId.HasValue != workspaceGeneration.HasValue)
            throw new ArgumentException(
                "WorkspaceId and WorkspaceGeneration must either both be present or both be absent.");
        if (workspaceId is Guid id && id == Guid.Empty)
            throw new ArgumentException("WorkspaceId cannot be an empty GUID.", nameof(workspaceId));
        if (workspaceGeneration is Guid generation && generation == Guid.Empty)
            throw new ArgumentException(
                "WorkspaceGeneration cannot be an empty GUID.",
                nameof(workspaceGeneration));

        NodeKey = nodeKey;
        ActionKey = actionKey;
        WorkingDirectoryIdentity = workingDirectoryIdentity;
        WorkspaceId = workspaceId;
        WorkspaceGeneration = workspaceGeneration;
    }

    public string NodeKey { get; }
    public string ActionKey { get; }
    public string WorkingDirectoryIdentity { get; }
    public Guid? WorkspaceId { get; }
    public Guid? WorkspaceGeneration { get; }
    public bool HasWorkspaceIncarnation => WorkspaceId.HasValue;

    public DurableOperationContext ForAction(string actionKey) =>
        new(
            NodeKey,
            OperationIdentity.NormalizeIdentityComponent(actionKey, nameof(actionKey)),
            WorkingDirectoryIdentity,
            WorkspaceId,
            WorkspaceGeneration);
}

/// <summary>
/// Deterministic identities for side effects inside an ephemeral Developer candidate copy. The
/// parent workspace incarnation and durable Developer node key are stable across worker takeover,
/// while the random physical session path is deliberately excluded.
/// </summary>
public static class DeveloperDurableOperationContextFactory
{
    private static readonly Guid WorkspaceIdNamespace =
        Guid.Parse("a85941e1-41ab-4c98-878a-de7afecfaa48");
    private static readonly Guid WorkspaceGenerationNamespace =
        Guid.Parse("a6379cf4-2f49-4717-aa84-c9c61e82ebaa");

    public static DeveloperCommandWorkspaceContext CreateWorkspace(
        Guid parentWorkspaceId,
        Guid parentWorkspaceGeneration,
        string developerNodeKey)
    {
        if (parentWorkspaceId == Guid.Empty)
            throw new ArgumentException("Parent WorkspaceId cannot be empty.", nameof(parentWorkspaceId));
        if (parentWorkspaceGeneration == Guid.Empty)
            throw new ArgumentException(
                "Parent WorkspaceGeneration cannot be empty.",
                nameof(parentWorkspaceGeneration));

        var nodeKey = OperationIdentity.NormalizeIdentityComponent(
            developerNodeKey,
            nameof(developerNodeKey));
        var workspaceId = OperationIdentity.CreateUuidV5(
            WorkspaceIdNamespace,
            $"developer-command-workspace/v1\n{parentWorkspaceId:D}\n{nodeKey}");
        var generation = OperationIdentity.CreateUuidV5(
            WorkspaceGenerationNamespace,
            $"developer-command-workspace-generation/v1\n{parentWorkspaceGeneration:D}\n{nodeKey}");
        var nodeKeyHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(nodeKey))).ToLowerInvariant();
        return new DeveloperCommandWorkspaceContext(
            $"developer-session/{workspaceId:N}",
            workspaceId,
            generation,
            parentWorkspaceId,
            parentWorkspaceGeneration,
            nodeKeyHash);
    }

    public static DurableOperationContext CreateCommandAction(
        string developerNodeKey,
        int sessionRound,
        DeveloperCommandWorkspaceContext workspace) =>
        CreateAction(developerNodeKey, sessionRound, workspace, "command", "execute");

    public static DurableOperationContext CreateFileAction(
        string developerNodeKey,
        int sessionRound,
        DeveloperCommandWorkspaceContext workspace) =>
        CreateAction(developerNodeKey, sessionRound, workspace, "file", "mutate");
    public static DurableOperationContext CreateInspectionAction(
        string developerNodeKey,
        int sessionRound,
        DeveloperCommandWorkspaceContext workspace) =>
        CreateAction(developerNodeKey, sessionRound, workspace, "inspection", "inspect");

    private static DurableOperationContext CreateAction(
        string developerNodeKey,
        int sessionRound,
        DeveloperCommandWorkspaceContext workspace,
        string category,
        string actionKey)
    {
        if (sessionRound <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(sessionRound),
                "Developer session round must be positive.");
        ArgumentNullException.ThrowIfNull(workspace);
        var nodeKey = OperationIdentity.NormalizeIdentityComponent(
            developerNodeKey,
            nameof(developerNodeKey));
        return new DurableOperationContext(
            $"{nodeKey}/session/{category}/{sessionRound:D4}",
            actionKey,
            workspace.WorkingDirectoryIdentity,
            workspace.WorkspaceId,
            workspace.WorkspaceGeneration);
    }
}

public enum SourceIntegrationMutationPhase : byte
{
    Apply = 0,
    Rollback = 1
}

/// <summary>
/// Stable side-effect identity for mutations of the caller-owned source checkout. The physical
/// source path is excluded; source incarnation and patch-set digest are frozen into logical identity.
/// </summary>
public static class SourceIntegrationDurableOperationContextFactory
{
    public static DurableOperationContext Create(
        Guid sourceId,
        Guid sourceGeneration,
        string patchSetHash,
        SourceIntegrationMutationPhase phase)
    {
        if (sourceId == Guid.Empty)
            throw new ArgumentException("SourceId cannot be empty.", nameof(sourceId));
        if (sourceGeneration == Guid.Empty)
            throw new ArgumentException("SourceGeneration cannot be empty.", nameof(sourceGeneration));
        ArgumentException.ThrowIfNullOrWhiteSpace(patchSetHash);
        if (patchSetHash.Length != 64 || !patchSetHash.All(char.IsAsciiHexDigit))
            throw new ArgumentException("PatchSetHash must be a SHA-256 digest.", nameof(patchSetHash));
        if (!Enum.IsDefined(phase))
            throw new ArgumentOutOfRangeException(nameof(phase));

        var phaseName = phase == SourceIntegrationMutationPhase.Apply ? "apply" : "rollback";
        return new DurableOperationContext(
            $"source-integration/{phaseName}/{patchSetHash.ToLowerInvariant()}",
            "mutate",
            $"source/{sourceId:N}",
            sourceId,
            sourceGeneration);
    }
}

public enum DurableOperationStatus : byte
{
    Prepared = 0,
    Dispatched = 1,
    Observed = 2,
    Verified = 3,
    Failed = 4,
    ManualRecovery = 5
}

public enum DurableReplayClass : byte
{
    Never = 0,
    VerifyThenRetry = 1,
    ReplaySafe = 2
}

public static class DurableCommandContractVersions
{
    public const short OperationSchemaVersion = 2;
    public const short ReceiptSchemaVersion = 2;
}

public sealed record DurableCommandRequest(
    DurableOperationContext Context,
    ShellCommand Command,
    string WorkspaceFingerprint,
    DurableReplayClass ReplayClass,
    string HandlerVersion,
    short OperationSchemaVersion = DurableCommandContractVersions.OperationSchemaVersion,
    short ReceiptSchemaVersion = DurableCommandContractVersions.ReceiptSchemaVersion);

public sealed record DurableOperationDefinition(
    Guid OperationId,
    Guid NodeExecutionId,
    string NodeKey,
    string NodeInputHash,
    string NodeType,
    string NodeHandlerVersion,
    short NodeSchemaVersion,
    string ActionKey,
    string ActionType,
    DurableReplayClass ReplayClass,
    string InputHash,
    string HandlerVersion,
    short OperationSchemaVersion,
    short ReceiptSchemaVersion,
 DurableCommandExecutionContract? CommandExecutionContract = null);

public sealed record DurableOperationSnapshot(
    Guid OperationId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    string NodeKey,
    string ActionKey,
    string InputHash,
    DurableOperationStatus Status,
    DurableReplayClass ReplayClass,
    int DispatchCount,
    string? ExternalIdentity,
    string? ReceiptJson,
    string? ReceiptHash,
    short? ReceiptSchemaVersion,
    string? FailureClass,
    string? ErrorCode,
    string? RetryDisposition);

/// <summary>
/// Result of atomically attempting to consume the first physical-dispatch authorization. Only the
/// caller that changed Prepared to Dispatched may perform the initial external side effect.
/// </summary>
public sealed record DurableDispatchAuthorization(
    DurableOperationSnapshot Snapshot,
    bool DispatchGranted,
    bool DispatchOwnedByCurrentLease);

/// <summary>
/// Durable persistence boundary for physical side effects. All reads that can influence dispatch or
/// reconciliation must validate the active job lease, fencing token, and Running run attempt.
/// Implementations must atomically persist an observation receipt and transition Dispatched to Observed.
/// </summary>
public interface IDurableOperationStore
{
    bool IsDurable { get; }

    Task<DurableOperationSnapshot> GetOrPrepareAsync(
        AgentJournalExecutionLease lease,
        DurableOperationDefinition definition,
        CancellationToken cancellationToken = default);

    Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string externalIdentity,
        CancellationToken cancellationToken = default,
        DurableCommandApprovalRequirement approvalRequirement = default);

    Task<DurableOperationSnapshot> ObserveAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string observationType,
        string receiptJson,
        string receiptHash,
        short receiptSchemaVersion,
        CancellationToken cancellationToken = default);

    Task<DurableOperationSnapshot> VerifyAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string verificationHash,
        CancellationToken cancellationToken = default);

    Task<DurableOperationSnapshot> MarkManualRecoveryAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        string failureClass,
        string errorCode,
        CancellationToken cancellationToken = default);
}

public sealed class DisabledDurableOperationStore : IDurableOperationStore
{
    public static DisabledDurableOperationStore Instance { get; } = new();

    public bool IsDurable => false;

    private DisabledDurableOperationStore() { }

    private static InvalidOperationException Disabled() =>
        new("Durable operation storage is not configured.");

    public Task<DurableOperationSnapshot> GetOrPrepareAsync(AgentJournalExecutionLease lease, DurableOperationDefinition definition, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<DurableDispatchAuthorization> AuthorizeDispatchAsync(AgentJournalExecutionLease lease, Guid operationId, string externalIdentity, CancellationToken cancellationToken = default, DurableCommandApprovalRequirement approvalRequirement = default) => throw Disabled();
    public Task<DurableOperationSnapshot> ObserveAsync(AgentJournalExecutionLease lease, Guid operationId, string observationType, string receiptJson, string receiptHash, short receiptSchemaVersion, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<DurableOperationSnapshot> VerifyAsync(AgentJournalExecutionLease lease, Guid operationId, string verificationHash, CancellationToken cancellationToken = default) => throw Disabled();
    public Task<DurableOperationSnapshot> MarkManualRecoveryAsync(AgentJournalExecutionLease lease, Guid operationId, string failureClass, string errorCode, CancellationToken cancellationToken = default) => throw Disabled();
}

public interface IDurableCommandDispatcher
{
    Task<CommandResult> DispatchAsync(
        string externalExecutionIdentity,
        CancellationToken cancellationToken);

    Task<CommandDispatchReconciliation> ReconcileAsync(
        string externalExecutionIdentity,
        CancellationToken cancellationToken);

    Task CleanupAsync(
        string externalExecutionIdentity,
        CancellationToken cancellationToken);
}

public interface IDurableCommandExecutor
{
    Task<CommandResult> ExecuteAsync(
        DurableCommandRequest request,
        IDurableCommandDispatcher dispatcher,
        CancellationToken cancellationToken);
}

public interface IWorkspaceFingerprintProvider
{
    Task<string> ComputeAsync(string workspaceRoot, CancellationToken cancellationToken);
}

/// <summary>
/// Opaque, versioned fingerprint of the effective process/container environment used for one
/// command. Only the backend name and digest are safe to place in durable operation input; raw
/// host paths and environment values must remain inside the provider.
/// </summary>
public sealed record CommandExecutionEnvironmentFingerprint(
    short SchemaVersion,
    string Backend,
    string Sha256);

public interface ICommandExecutionEnvironmentFingerprintProvider
{
    CommandExecutionEnvironmentFingerprint Compute(
        ShellCommand command,
        string workingDirectoryIdentity);

    CommandTargetEnvironmentFingerprint ComputeTarget();
}

public static class CommandExecutionEnvironmentFingerprintLimits
{
    public const short CurrentSchemaVersion = 2;
    public const int MaximumCanonicalBytes = 131_072;
    public const int MaximumEnvironmentVariables = 128;
    public const int MaximumSourceEnvironmentVariables = 4_096;
    public const int MaximumEnvironmentNameCharacters = 256;
    public const int MaximumEnvironmentValueCharacters = 65_536;
    public const int MaximumConfigurationValueCharacters = 4_096;
}

public static class DurableOperationPayloadLimits
{
    public const int MaximumReceiptCharacters = 2_000_000;
    public const long MaximumReceiptStorageBytes = 4_000_000;
}







