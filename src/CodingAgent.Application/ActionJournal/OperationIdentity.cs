using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace CodingAgent.Application.ActionJournal;

public sealed record OperationInputEnvelope
{
    public OperationInputEnvelope(
        string actionType,
        string handlerVersion,
        object? semanticInput,
        object? environmentFingerprint,
        object? verificationContract)
    {
        ActionType = OperationIdentity.NormalizeIdentityComponent(actionType, nameof(actionType));
        HandlerVersion = OperationIdentity.NormalizeIdentityComponent(handlerVersion, nameof(handlerVersion));
        SemanticInput = semanticInput;
        EnvironmentFingerprint = environmentFingerprint;
        VerificationContract = verificationContract;
    }

    [JsonPropertyName("canonicalVersion")]
    public int CanonicalVersion { get; } = CanonicalJsonV1.Version;

    [JsonPropertyName("actionType")]
    public string ActionType { get; }

    [JsonPropertyName("handlerVersion")]
    public string HandlerVersion { get; }

    [JsonPropertyName("semanticInput")]
    public object? SemanticInput { get; }

    [JsonPropertyName("environmentFingerprint")]
    public object? EnvironmentFingerprint { get; }

    [JsonPropertyName("verificationContract")]
    public object? VerificationContract { get; }
}

public sealed record CanonicalInputFingerprint(
    int CanonicalVersion,
    string CanonicalJson,
    string InputHash);

public sealed record RunAttemptIdentity(
    Guid JobId,
    int AttemptNo,
    Guid RunAttemptId);

public sealed record NodeExecutionIdentity(
    RunAttemptIdentity RunAttempt,
    string NodeKey,
    Guid NodeExecutionId);

public sealed record PreparedOperationIdentity(
    NodeExecutionIdentity Node,
    string ActionKey,
    string ActionType,
    CanonicalInputFingerprint Input,
    Guid OperationId);

public enum JournalIdentityConsistencyKind
{
    Equivalent = 0,
    DifferentLogicalIdentity = 1,
    DeterminismViolation = 2,
    InputHashCollision = 3,
    RunAttemptIdCollision = 4,
    NodeExecutionIdCollision = 5,
    OperationIdCollision = 6
}

public sealed record JournalIdentityConsistencyResult(
    JournalIdentityConsistencyKind Kind,
    string Message)
{
    public bool HasConflict => Kind is not JournalIdentityConsistencyKind.Equivalent
        and not JournalIdentityConsistencyKind.DifferentLogicalIdentity;
}

/// <summary>
/// Pure, versioned identity and consistency functions for Action Journal P0.
/// </summary>
public static class OperationIdentity
{
    public const string RunIdIdentityVersion = "run/v1";
    public const string RunAttemptIdentityVersion = "run-attempt/v1";
    public const string NodeExecutionIdentityVersion = "node/v1";
    public const string OperationIdentityVersion = "operation/v1";
    public const string CommandApprovalIdentityVersion = "command-approval/v1";

    // Stable UUIDv5 namespace reserved for durable run IDs.
    public static readonly Guid RunIdNamespace = Guid.Parse("e453b648-b01f-5f31-8310-41c620ec4432");
    // UUIDv5(URL namespace, "urn:coding-agent:journal:run-attempt:v1").
    public static readonly Guid RunAttemptNamespace = Guid.Parse("edce36b1-3381-56ea-b266-aae1e2db3b33");
    public static readonly Guid NodeExecutionNamespace = Guid.Parse("8dd3d76d-4a4d-5f31-91d0-63a5f01acb33");
    public static readonly Guid OperationNamespace = Guid.Parse("f6223ea3-37f7-56a6-916e-bf0a95a7713a");
    // UUIDv5(URL namespace, "urn:coding-agent:command-approval:v1").
    public static readonly Guid CommandApprovalNamespace = Guid.Parse("57701fda-013f-599c-b0ce-4a16c34da6fc");
    // UUIDv5(URL namespace, "urn:coding-agent:conversation-entry:v1").
    public static readonly Guid ConversationEntryNamespace = Guid.Parse("e974926a-7e34-5871-bdf6-0f249d632a5e");

    public static RunAttemptIdentity CreateRunAttempt(Guid jobId, int attemptNo)
    {
        var runAttemptId = CreateRunAttemptId(jobId, attemptNo);
        return new RunAttemptIdentity(jobId, attemptNo, runAttemptId);
    }

    public static Guid CreateRunId(Guid jobId, int attemptNo)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("Job ID cannot be empty.", nameof(jobId));
        if (attemptNo <= 0) throw new ArgumentOutOfRangeException(nameof(attemptNo), "Attempt number must be positive.");

        var name = string.Concat(
            RunIdIdentityVersion, "\n",
            FormatGuid(jobId), "\n",
            attemptNo.ToString(CultureInfo.InvariantCulture));
        return CreateUuidV5(RunIdNamespace, name);
    }

    public static Guid CreateRunAttemptId(Guid jobId, int attemptNo)
    {
        if (jobId == Guid.Empty) throw new ArgumentException("Job ID cannot be empty.", nameof(jobId));
        if (attemptNo <= 0) throw new ArgumentOutOfRangeException(nameof(attemptNo), "Attempt number must be positive.");

        var name = string.Concat(
            RunAttemptIdentityVersion, "\n",
            FormatGuid(jobId), "\n",
            attemptNo.ToString(CultureInfo.InvariantCulture));
        return CreateUuidV5(RunAttemptNamespace, name);
    }

    public static Guid CreateCommandApprovalId(Guid operationId)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("Operation ID cannot be empty.", nameof(operationId));

        var name = string.Concat(
            CommandApprovalIdentityVersion, "\n",
            FormatGuid(operationId));
        return CreateUuidV5(CommandApprovalNamespace, name);
    }

    public static NodeExecutionIdentity CreateNode(RunAttemptIdentity runAttempt, string nodeKey)
    {
        ArgumentNullException.ThrowIfNull(runAttempt);
        var normalizedNodeKey = NormalizeIdentityComponent(nodeKey, nameof(nodeKey));
        var nodeExecutionId = CreateNodeExecutionId(runAttempt.RunAttemptId, normalizedNodeKey);
        return new NodeExecutionIdentity(runAttempt, normalizedNodeKey, nodeExecutionId);
    }

    public static Guid CreateConversationEntryId(Guid runId, string eventKey)
    {
        if (runId == Guid.Empty)
            throw new ArgumentException("Run ID cannot be empty.", nameof(runId));

        var normalizedEventKey = NormalizeIdentityComponent(eventKey, nameof(eventKey));
        var name = string.Concat(
            "conversation-entry/v1\n",
            FormatGuid(runId), "\n",
            normalizedEventKey);
        return CreateUuidV5(ConversationEntryNamespace, name);
    }

    public static Guid CreateNodeExecutionId(Guid runAttemptId, string nodeKey)
    {
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));

        var normalizedNodeKey = NormalizeIdentityComponent(nodeKey, nameof(nodeKey));
        var name = string.Concat(
            NodeExecutionIdentityVersion, "\n",
            FormatGuid(runAttemptId), "\n",
            normalizedNodeKey);
        return CreateUuidV5(NodeExecutionNamespace, name);
    }

    public static CanonicalInputFingerprint ComputeInputFingerprint(OperationInputEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var canonicalBytes = CanonicalJsonV1.SerializeToUtf8Bytes(envelope);
        var inputHash = Convert.ToHexString(SHA256.HashData(canonicalBytes)).ToLowerInvariant();
        return new CanonicalInputFingerprint(
            CanonicalJsonV1.Version,
            Encoding.UTF8.GetString(canonicalBytes),
            inputHash);
    }

    public static string ComputeInputHash(OperationInputEnvelope envelope) =>
        ComputeInputFingerprint(envelope).InputHash;

    public static PreparedOperationIdentity CreateOperation(
        Guid jobId,
        int attemptNo,
        string nodeKey,
        string actionKey,
        OperationInputEnvelope envelope) =>
        CreateOperation(CreateNode(CreateRunAttempt(jobId, attemptNo), nodeKey), actionKey, envelope);

    public static PreparedOperationIdentity CreateOperation(
        NodeExecutionIdentity node,
        string actionKey,
        OperationInputEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(envelope);

        var normalizedActionKey = NormalizeIdentityComponent(actionKey, nameof(actionKey));
        var fingerprint = ComputeInputFingerprint(envelope);
        var operationId = CreateOperationId(
            node.RunAttempt.RunAttemptId,
            node.NodeKey,
            normalizedActionKey,
            envelope.ActionType,
            fingerprint.InputHash);

        return new PreparedOperationIdentity(
            node,
            normalizedActionKey,
            envelope.ActionType,
            fingerprint,
            operationId);
    }

    public static Guid CreateOperationId(
        Guid runAttemptId,
        string nodeKey,
        string actionKey,
        string actionType,
        string inputHash)
    {
        if (runAttemptId == Guid.Empty)
            throw new ArgumentException("Run attempt ID cannot be empty.", nameof(runAttemptId));

        var normalizedNodeKey = NormalizeIdentityComponent(nodeKey, nameof(nodeKey));
        var normalizedActionKey = NormalizeIdentityComponent(actionKey, nameof(actionKey));
        var normalizedActionType = NormalizeIdentityComponent(actionType, nameof(actionType));
        var normalizedInputHash = NormalizeSha256(inputHash, nameof(inputHash));
        var name = string.Concat(
            OperationIdentityVersion, "\n",
            FormatGuid(runAttemptId), "\n",
            normalizedNodeKey, "\n",
            normalizedActionKey, "\n",
            normalizedActionType, "\n",
            normalizedInputHash);
        return CreateUuidV5(OperationNamespace, name);
    }

    public static JournalIdentityConsistencyResult ComparePersistedRunAttempt(
        RunAttemptIdentity requested,
        RunAttemptIdentity persisted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);

        var sameLogicalKey = requested.JobId == persisted.JobId && requested.AttemptNo == persisted.AttemptNo;
        if (sameLogicalKey && requested.RunAttemptId == persisted.RunAttemptId)
            return Equivalent("Persisted run attempt is an idempotent match.");
        if (sameLogicalKey || requested.RunAttemptId == persisted.RunAttemptId)
        {
            return Conflict(
                JournalIdentityConsistencyKind.RunAttemptIdCollision,
                "RunAttemptId does not map one-to-one to (JobId, AttemptNo).");
        }

        return Different("Run attempts have different logical keys.");
    }

    public static JournalIdentityConsistencyResult ComparePersistedNode(
        NodeExecutionIdentity requested,
        NodeExecutionIdentity persisted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);

        var runResult = ComparePersistedRunAttempt(requested.RunAttempt, persisted.RunAttempt);
        if (runResult.HasConflict) return runResult;
        if (runResult.Kind == JournalIdentityConsistencyKind.DifferentLogicalIdentity)
        {
            return requested.NodeExecutionId == persisted.NodeExecutionId
                ? Conflict(
                    JournalIdentityConsistencyKind.NodeExecutionIdCollision,
                    "NodeExecutionId maps to different run attempts.")
                : Different("Nodes belong to different run attempts.");
        }

        var sameNodeKey = string.Equals(requested.NodeKey, persisted.NodeKey, StringComparison.Ordinal);
        if (sameNodeKey && requested.NodeExecutionId == persisted.NodeExecutionId)
            return Equivalent("Persisted node is an idempotent match.");
        if (sameNodeKey || requested.NodeExecutionId == persisted.NodeExecutionId)
        {
            return Conflict(
                JournalIdentityConsistencyKind.NodeExecutionIdCollision,
                "NodeExecutionId does not map one-to-one to (RunAttemptId, NodeKey).");
        }

        return Different("Nodes have different logical keys.");
    }
    /// <summary>
    /// Compares a requested operation with a persisted operation after a unique-key or ID conflict.
    /// It distinguishes an idempotent replay, a same-key determinism violation, and hash/UUID collisions.
    /// </summary>
    public static JournalIdentityConsistencyResult ComparePersistedOperation(
        PreparedOperationIdentity requested,
        PreparedOperationIdentity persisted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);

        var requestedRun = requested.Node.RunAttempt;
        var persistedRun = persisted.Node.RunAttempt;
        var sameRunKey = requestedRun.JobId == persistedRun.JobId &&
            requestedRun.AttemptNo == persistedRun.AttemptNo;

        if (sameRunKey && requestedRun.RunAttemptId != persistedRun.RunAttemptId ||
            requestedRun.RunAttemptId == persistedRun.RunAttemptId && !sameRunKey)
        {
            return Conflict(
                JournalIdentityConsistencyKind.RunAttemptIdCollision,
                "RunAttemptId does not map one-to-one to (JobId, AttemptNo).");
        }

        if (!sameRunKey)
        {
            if (requested.Node.NodeExecutionId == persisted.Node.NodeExecutionId)
                return Conflict(JournalIdentityConsistencyKind.NodeExecutionIdCollision, "NodeExecutionId maps to different run attempts.");
            if (requested.OperationId == persisted.OperationId)
                return Conflict(JournalIdentityConsistencyKind.OperationIdCollision, "OperationId maps to different run attempts.");
            return Different("Operations belong to different run attempts.");
        }

        var sameNodeKey = string.Equals(requested.Node.NodeKey, persisted.Node.NodeKey, StringComparison.Ordinal);
        if (sameNodeKey && requested.Node.NodeExecutionId != persisted.Node.NodeExecutionId ||
            requested.Node.NodeExecutionId == persisted.Node.NodeExecutionId && !sameNodeKey)
        {
            return Conflict(
                JournalIdentityConsistencyKind.NodeExecutionIdCollision,
                "NodeExecutionId does not map one-to-one to (RunAttemptId, NodeKey).");
        }

        if (!sameNodeKey)
        {
            if (requested.OperationId == persisted.OperationId)
                return Conflict(JournalIdentityConsistencyKind.OperationIdCollision, "OperationId maps to different node keys.");
            return Different("Operations belong to different node keys.");
        }

        var sameActionKey = string.Equals(requested.ActionKey, persisted.ActionKey, StringComparison.Ordinal);
        if (!sameActionKey)
        {
            if (requested.OperationId == persisted.OperationId)
                return Conflict(JournalIdentityConsistencyKind.OperationIdCollision, "OperationId maps to different action keys.");
            return Different("Operations have different action keys.");
        }

        var sameActionType = string.Equals(requested.ActionType, persisted.ActionType, StringComparison.Ordinal);
        var sameInputHash = string.Equals(requested.Input.InputHash, persisted.Input.InputHash, StringComparison.Ordinal);
        if ((!sameActionType || !sameInputHash) && requested.OperationId == persisted.OperationId)
        {
            return Conflict(
                JournalIdentityConsistencyKind.OperationIdCollision,
                "OperationId maps to different action type or input hash.");
        }

        if (!sameActionType)
        {
            return Conflict(
                JournalIdentityConsistencyKind.DeterminismViolation,
                "The same (NodeExecution, ActionKey) was prepared with a different ActionType.");
        }

        var inputResult = CompareInputForSameLogicalAction(requested.Input, persisted.Input);
        if (inputResult.Kind != JournalIdentityConsistencyKind.Equivalent) return inputResult;

        if (requested.OperationId != persisted.OperationId)
        {
            return Conflict(
                JournalIdentityConsistencyKind.OperationIdCollision,
                "Equivalent operation inputs produced different OperationId values.");
        }

        return Equivalent("Persisted operation is an idempotent match.");
    }

    public static JournalIdentityConsistencyResult CompareInputForSameLogicalAction(
        CanonicalInputFingerprint requested,
        CanonicalInputFingerprint persisted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);

        if (requested.CanonicalVersion != persisted.CanonicalVersion)
        {
            return Conflict(
                JournalIdentityConsistencyKind.DeterminismViolation,
                "The same logical action used a different canonical JSON version.");
        }

        var sameHash = string.Equals(requested.InputHash, persisted.InputHash, StringComparison.Ordinal);
        var sameCanonicalJson = string.Equals(requested.CanonicalJson, persisted.CanonicalJson, StringComparison.Ordinal);
        if (sameHash && !sameCanonicalJson)
        {
            return Conflict(
                JournalIdentityConsistencyKind.InputHashCollision,
                "The same InputHash maps to different canonical input bytes.");
        }

        if (!sameHash)
        {
            return Conflict(
                JournalIdentityConsistencyKind.DeterminismViolation,
                "The same logical action was prepared with a different InputHash.");
        }

        return sameCanonicalJson
            ? Equivalent("Canonical inputs are identical.")
            : Conflict(JournalIdentityConsistencyKind.InputHashCollision, "Canonical input collision detected.");
    }

    internal static Guid CreateUuidV5(Guid namespaceId, string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        Span<byte> namespaceBytes = stackalloc byte[16];
        if (!namespaceId.TryWriteBytes(namespaceBytes, bigEndian: true, out var bytesWritten) || bytesWritten != 16)
            throw new InvalidOperationException("Unable to encode UUID namespace.");

        var nameBytes = Encoding.UTF8.GetBytes(name);
        var payload = GC.AllocateUninitializedArray<byte>(namespaceBytes.Length + nameBytes.Length);
        namespaceBytes.CopyTo(payload);
        nameBytes.CopyTo(payload.AsSpan(namespaceBytes.Length));

        var hash = SHA1.HashData(payload); // UUIDv5 requires SHA-1 by RFC 9562.
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    internal static string NormalizeIdentityComponent(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        var normalized = CanonicalJsonV1.NormalizeString(value);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new ArgumentException("Identity component cannot be empty or whitespace.", parameterName);
        if (normalized.Contains('\n'))
            throw new ArgumentException("Identity component cannot contain line breaks.", parameterName);
        return normalized;
    }

    private static string NormalizeSha256(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)))
            throw new ArgumentException("SHA-256 value must contain exactly 64 hexadecimal characters.", parameterName);
        return value.ToLowerInvariant();
    }

    private static string FormatGuid(Guid value) => value.ToString("D").ToLowerInvariant();

    private static JournalIdentityConsistencyResult Equivalent(string message) =>
        new(JournalIdentityConsistencyKind.Equivalent, message);

    private static JournalIdentityConsistencyResult Different(string message) =>
        new(JournalIdentityConsistencyKind.DifferentLogicalIdentity, message);

    private static JournalIdentityConsistencyResult Conflict(JournalIdentityConsistencyKind kind, string message) =>
        new(kind, message);
}



