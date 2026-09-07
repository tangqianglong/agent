namespace CodingAgent.Api.CommandApprovals;

public interface ICommandApprovalOperatorStore
{
    Task<CommandApprovalOperatorPage> ListPendingAsync(
        string projectScopeSha256,
        string? cursor,
        int pageSize,
        CancellationToken cancellationToken);

    Task<CommandApprovalOperatorDetail?> GetAsync(
        Guid approvalId,
        string projectScopeSha256,
        CancellationToken cancellationToken);

    Task<CommandApprovalDecisionResponse> DecideAsync(
        CommandApprovalDecisionCommand command,
        CancellationToken cancellationToken);
}
