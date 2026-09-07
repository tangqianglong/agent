namespace CodingAgent.Application.ActionJournal;

/// <summary>
/// Stable schema and status values for exact, one-shot durable command approval capabilities.
/// This contract does not enable command approval by itself; callers must explicitly supply a
/// <see cref="DurableCommandApprovalRequirement.Required"/> requirement at dispatch time.
/// </summary>
public static class DurableCommandApprovalContractProtocol
{
    public const short CurrentRequestSchemaVersion = 1;
}

public enum DurableCommandApprovalStatus : byte
{
    Pending = 0,
    Granted = 1,
    Denied = 2,
    Expired = 3,
    Consumed = 4,
    Cancelled = 5
}

/// <summary>
/// Canonical immutable binding covered by a durable command approval. Every digest is required to
/// be an already-normalized lowercase SHA-256 value; constructors reject rather than normalize
/// non-canonical input so the proof cannot hide representation drift.
/// </summary>
public sealed record DurableCommandApprovalBinding
{
    public DurableCommandApprovalBinding(
        short requestSchemaVersion,
        short commandFingerprintSchemaVersion,
        string commandFingerprintSha256,
        short workspaceFingerprintSchemaVersion,
        string workspaceFingerprintSha256,
        short hardPolicySchemaVersion,
        string hardPolicySha256,
        short authorizationPolicySchemaVersion,
        string authorizationPolicySha256,
        short executionEnvironmentSchemaVersion,
        string executionEnvironmentSha256,
        short targetEnvironmentSchemaVersion,
        string targetEnvironmentSha256,
        short toolArtifactSchemaVersion,
        string toolArtifactSha256,
        string operationInputHash)
    {
        if (requestSchemaVersion != DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion)
            throw new ArgumentOutOfRangeException(
                nameof(requestSchemaVersion),
                $"Command approval request schema must be {DurableCommandApprovalContractProtocol.CurrentRequestSchemaVersion}.");

        RequestSchemaVersion = requestSchemaVersion;
        CommandFingerprintSchemaVersion = ValidateSchemaVersion(
            commandFingerprintSchemaVersion,
            nameof(commandFingerprintSchemaVersion));
        CommandFingerprintSha256 = ValidateSha256(
            commandFingerprintSha256,
            nameof(commandFingerprintSha256));
        WorkspaceFingerprintSchemaVersion = ValidateSchemaVersion(
            workspaceFingerprintSchemaVersion,
            nameof(workspaceFingerprintSchemaVersion));
        WorkspaceFingerprintSha256 = ValidateSha256(
            workspaceFingerprintSha256,
            nameof(workspaceFingerprintSha256));
        HardPolicySchemaVersion = ValidateSchemaVersion(
            hardPolicySchemaVersion,
            nameof(hardPolicySchemaVersion));
        HardPolicySha256 = ValidateSha256(hardPolicySha256, nameof(hardPolicySha256));
        AuthorizationPolicySchemaVersion = ValidateSchemaVersion(
            authorizationPolicySchemaVersion,
            nameof(authorizationPolicySchemaVersion));
        AuthorizationPolicySha256 = ValidateSha256(
            authorizationPolicySha256,
            nameof(authorizationPolicySha256));
        ExecutionEnvironmentSchemaVersion = ValidateSchemaVersion(
            executionEnvironmentSchemaVersion,
            nameof(executionEnvironmentSchemaVersion));
        ExecutionEnvironmentSha256 = ValidateSha256(
            executionEnvironmentSha256,
            nameof(executionEnvironmentSha256));
        TargetEnvironmentSchemaVersion = ValidateSchemaVersion(
            targetEnvironmentSchemaVersion,
            nameof(targetEnvironmentSchemaVersion));
        TargetEnvironmentSha256 = ValidateSha256(
            targetEnvironmentSha256,
            nameof(targetEnvironmentSha256));
        ToolArtifactSchemaVersion = ValidateSchemaVersion(
            toolArtifactSchemaVersion,
            nameof(toolArtifactSchemaVersion));
        ToolArtifactSha256 = ValidateSha256(toolArtifactSha256, nameof(toolArtifactSha256));
        OperationInputHash = ValidateSha256(operationInputHash, nameof(operationInputHash));
    }

    public short RequestSchemaVersion { get; }
    public short CommandFingerprintSchemaVersion { get; }
    public string CommandFingerprintSha256 { get; }
    public short WorkspaceFingerprintSchemaVersion { get; }
    public string WorkspaceFingerprintSha256 { get; }
    public short HardPolicySchemaVersion { get; }
    public string HardPolicySha256 { get; }
    public short AuthorizationPolicySchemaVersion { get; }
    public string AuthorizationPolicySha256 { get; }
    public short ExecutionEnvironmentSchemaVersion { get; }
    public string ExecutionEnvironmentSha256 { get; }
    public short TargetEnvironmentSchemaVersion { get; }
    public string TargetEnvironmentSha256 { get; }
    public short ToolArtifactSchemaVersion { get; }
    public string ToolArtifactSha256 { get; }
    public string OperationInputHash { get; }

    private static short ValidateSchemaVersion(short value, string parameterName)
    {
        if (value <= 0)
            throw new ArgumentOutOfRangeException(parameterName, "Command approval schema versions must be positive.");
        return value;
    }

    private static string ValidateSha256(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Length != 64 || value.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new ArgumentException(
                "Command approval digests must be canonical lowercase SHA-256 values.",
                parameterName);
        }
        return value;
    }
}

/// <summary>An exact approval capability identifying one immutable request and its full binding.</summary>
public sealed record DurableCommandApprovalProof
{
    public DurableCommandApprovalProof(Guid approvalId, DurableCommandApprovalBinding binding)
    {
        if (approvalId == Guid.Empty)
            throw new ArgumentException("ApprovalId cannot be an empty GUID.", nameof(approvalId));

        ApprovalId = approvalId;
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
    }

    public Guid ApprovalId { get; }
    public DurableCommandApprovalBinding Binding { get; }
}

/// <summary>
/// Explicit dispatch authorization mode. The default value is <see cref="NoApprovalRequired"/> so
/// existing feature-off callers retain their current behavior, while approval-gated dispatch must
/// opt into <see cref="Required"/> with an exact proof. A persisted approval request can never be
/// bypassed by the no-approval mode.
/// </summary>
public readonly record struct DurableCommandApprovalRequirement
{
    private DurableCommandApprovalRequirement(DurableCommandApprovalProof proof)
    {
        Proof = proof ?? throw new ArgumentNullException(nameof(proof));
    }

    public DurableCommandApprovalProof? Proof { get; }
    public bool IsRequired => Proof is not null;

    public static DurableCommandApprovalRequirement NoApprovalRequired => default;

    public static DurableCommandApprovalRequirement Required(DurableCommandApprovalProof proof) =>
        new(proof);
}
