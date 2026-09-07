using CodingAgent.Application.ActionJournal;
using CodingAgent.Domain.Models;

namespace CodingAgent.Api.CommandApprovals;

public sealed record CommandApprovalExpiryCursor(
    DateTimeOffset ExpiresAt,
    Guid ApprovalId);

public sealed record CommandApprovalExpiryCandidate(
    Guid ApprovalId,
    Guid JobId,
    Guid RunId,
    Guid RunAttemptId,
    Guid NodeExecutionId,
    Guid OperationId,
    DurableCommandApprovalStatus Status,
    DateTimeOffset ExpiresAt,
    DateTimeOffset UpdatedAt)
{
    public CommandApprovalExpiryCursor Cursor => new(ExpiresAt, ApprovalId);
}

public sealed record CommandApprovalExpiryResult(
    Guid ApprovalId,
    Guid OperationId,
    DurableCommandApprovalStatus Status,
    DateTimeOffset DecisionAt,
    DateTimeOffset UpdatedAt,
    bool IdempotentReplay,
    AgentJobStatus JobStatus,
    DateTimeOffset JobUpdatedAt,
    bool Requeued);

public interface ICommandApprovalExpiryStore
{
    Task<IReadOnlyList<CommandApprovalExpiryCandidate>> ListExpiredAsync(
        CommandApprovalExpiryCursor? after,
        int pageSize,
        CancellationToken cancellationToken);

    Task<CommandApprovalExpiryResult> ExpireAndRequeueAsync(
        CommandApprovalExpiryCandidate candidate,
        CancellationToken cancellationToken);
}

public sealed class CommandApprovalExpiryConflictException(
    int sqlErrorNumber,
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException)
{
    public int SqlErrorNumber { get; } = sqlErrorNumber;
}

public sealed class CommandApprovalExpiryIntegrityException(
    int sqlErrorNumber,
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException)
{
    public int SqlErrorNumber { get; } = sqlErrorNumber;
}

public sealed class CommandApprovalExpiryUnavailableException(
    string message,
    Exception? innerException = null) : InvalidOperationException(message, innerException);
