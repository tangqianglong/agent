namespace CodingAgent.Api.CommandApprovals;

public sealed class CommandApprovalOperatorInvalidRequestException(string message)
    : ArgumentException(message);

public sealed class CommandApprovalOperatorNotFoundException()
    : InvalidOperationException("The exact command approval execution scope was not found.");

public sealed class CommandApprovalOperatorConflictException(string message)
    : InvalidOperationException(message);

public sealed class CommandApprovalOperatorUnavailableException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
