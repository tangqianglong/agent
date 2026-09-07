namespace CodingAgent.Application.ActionJournal;

/// <summary>Versioned canonical identities used by the durable command approval flow.</summary>
public static class DurableCommandApprovalFlowContractProtocol
{
    public const short CommandFingerprintSchemaVersion = 1;
    public const short WorkspaceFingerprintSchemaVersion = 1;
}

public enum DurableCommandApprovalResolutionStatus : byte
{
    Missing = 0,
    Pending = 1,
    Granted = 2,
    Denied = 3,
    Expired = 4,
    Consumed = 5
}

/// <summary>
/// Resolver result for one exact command approval binding. Only Granted may carry a proof.
/// The executor validates both this shape and exact binding equality before dispatch authorization.
/// </summary>
public sealed record DurableCommandApprovalResolution(
    DurableCommandApprovalResolutionStatus Status,
    DurableCommandApprovalProof? Proof = null)
{
    public static DurableCommandApprovalResolution Missing { get; } =
        new(DurableCommandApprovalResolutionStatus.Missing);

    public static DurableCommandApprovalResolution Pending { get; } =
        new(DurableCommandApprovalResolutionStatus.Pending);

    public static DurableCommandApprovalResolution Denied { get; } =
        new(DurableCommandApprovalResolutionStatus.Denied);

    public static DurableCommandApprovalResolution Expired { get; } =
        new(DurableCommandApprovalResolutionStatus.Expired);

    public static DurableCommandApprovalResolution Consumed { get; } =
        new(DurableCommandApprovalResolutionStatus.Consumed);

    public static DurableCommandApprovalResolution Granted(DurableCommandApprovalProof proof) =>
        new(DurableCommandApprovalResolutionStatus.Granted, proof ?? throw new ArgumentNullException(nameof(proof)));
}

public interface IDurableCommandApprovalResolver
{
    Task<DurableCommandApprovalResolution> ResolveAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding expectedBinding,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Safe default when no durable approval persistence adapter is installed. Approval-gated commands
/// suspend instead of being authorized or dispatched.
/// </summary>
public sealed class FailClosedDurableCommandApprovalResolver : IDurableCommandApprovalResolver
{
    public static FailClosedDurableCommandApprovalResolver Instance { get; } = new();

    private FailClosedDurableCommandApprovalResolver()
    {
    }

    public Task<DurableCommandApprovalResolution> ResolveAsync(
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding expectedBinding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (operationId == Guid.Empty)
            throw new ArgumentException("OperationId cannot be empty.", nameof(operationId));
        ArgumentNullException.ThrowIfNull(expectedBinding);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(DurableCommandApprovalResolution.Missing);
    }
}

/// <summary>
/// Typed control flow for a command that must be durably suspended. Properties contain only lease
/// identity, an operation ID, and canonical digests; raw argv, paths, and environment values are absent.
/// </summary>
public sealed class DurableCommandApprovalWaitException : DurableOperationException
{
    public DurableCommandApprovalWaitException(
        DurableCommandApprovalResolutionStatus status,
        AgentJournalExecutionLease lease,
        Guid operationId,
        DurableCommandApprovalBinding binding)
        : base("Durable command dispatch is waiting for an exact approval capability.")
    {
        if (status is not (DurableCommandApprovalResolutionStatus.Missing or
            DurableCommandApprovalResolutionStatus.Pending))
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }
        if (operationId == Guid.Empty)
            throw new ArgumentException("OperationId cannot be empty.", nameof(operationId));

        Status = status;
        Lease = lease ?? throw new ArgumentNullException(nameof(lease));
        OperationId = operationId;
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
    }

    public DurableCommandApprovalResolutionStatus Status { get; }
    public AgentJournalExecutionLease Lease { get; }
    public Guid OperationId { get; }
    public DurableCommandApprovalBinding Binding { get; }
}

/// <summary>Typed terminal rejection for a denied or expired exact approval request.</summary>
public sealed class DurableCommandApprovalRejectedException : DurableOperationException
{
    public DurableCommandApprovalRejectedException(
        DurableCommandApprovalResolutionStatus status,
        Guid operationId,
        DurableCommandApprovalBinding binding)
        : base("Durable command dispatch was terminally rejected by its exact approval state.")
    {
        if (status is not (DurableCommandApprovalResolutionStatus.Denied or
            DurableCommandApprovalResolutionStatus.Expired))
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }
        if (operationId == Guid.Empty)
            throw new ArgumentException("OperationId cannot be empty.", nameof(operationId));

        Status = status;
        OperationId = operationId;
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
    }

    public DurableCommandApprovalResolutionStatus Status { get; }
    public Guid OperationId { get; }
    public DurableCommandApprovalBinding Binding { get; }
}
