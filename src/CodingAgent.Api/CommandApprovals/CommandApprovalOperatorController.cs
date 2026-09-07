using CodingAgent.Api.Middleware;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Security;
using CodingAgent.Application.ActionJournal;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.CommandApprovals;

[ApiController]
[Route("api/operator/command-approvals")]
public sealed class CommandApprovalOperatorController(
    ICommandApprovalOperatorStore store,
    CommandApprovalOperatorCredentialResolver credentials,
    AgentCommandApprovalOperatorOptions options) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<CommandApprovalOperatorPage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CommandApprovalOperatorPage>> ListPendingAsync(
        [FromQuery] string? cursor = null,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        CommandApprovalOperatorCredentialResolution credential;
        try
        {
            credential = await credentials.ResolveAsync(HttpContext, cancellationToken);
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            return OperatorUnavailable();
        }

        if (!credential.IsAuthenticated || credential.ProjectScopeSha256 is null)
            return AuthenticationRequired();
        if (!credential.CanRead)
            return AuthorizationForbidden();

        try
        {
            if (pageSize < 1 || pageSize > options.MaximumPageSize)
            {
                throw new CommandApprovalOperatorInvalidRequestException(
                    $"pageSize must be between 1 and {options.MaximumPageSize}.");
            }

            return Ok(await store.ListPendingAsync(
                credential.ProjectScopeSha256,
                cursor,
                pageSize,
                cancellationToken));
        }
        catch (CommandApprovalOperatorInvalidRequestException exception)
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid command-approval query",
                exception.Message));
        }
        catch (CommandApprovalOperatorUnavailableException)
        {
            return OperatorUnavailable();
        }
    }

    [HttpGet("{approvalId:guid}")]
    [ProducesResponseType<CommandApprovalOperatorDetail>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CommandApprovalOperatorDetail>> GetAsync(
        Guid approvalId,
        CancellationToken cancellationToken)
    {
        CommandApprovalOperatorCredentialResolution credential;
        try
        {
            credential = await credentials.ResolveAsync(HttpContext, cancellationToken);
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            return OperatorUnavailable();
        }

        if (!credential.IsAuthenticated || credential.ProjectScopeSha256 is null)
            return AuthenticationRequired();
        if (!credential.CanRead)
            return AuthorizationForbidden();

        try
        {
            var approval = await store.GetAsync(
                approvalId,
                credential.ProjectScopeSha256,
                cancellationToken);
            return approval is null ? NotFound() : Ok(approval);
        }
        catch (CommandApprovalOperatorInvalidRequestException exception)
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid command-approval identifier",
                exception.Message));
        }
        catch (CommandApprovalOperatorUnavailableException)
        {
            return OperatorUnavailable();
        }
    }

    [HttpPost("{approvalId:guid}/grant")]
    [ProducesResponseType<CommandApprovalDecisionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<CommandApprovalDecisionResponse>> GrantAsync(
        Guid approvalId,
        [FromBody] CommandApprovalDecisionRequest? request,
        CancellationToken cancellationToken) =>
        DecideAsync(approvalId, request, DurableCommandApprovalStatus.Granted, cancellationToken);

    [HttpPost("{approvalId:guid}/deny")]
    [ProducesResponseType<CommandApprovalDecisionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<ActionResult<CommandApprovalDecisionResponse>> DenyAsync(
        Guid approvalId,
        [FromBody] CommandApprovalDecisionRequest? request,
        CancellationToken cancellationToken) =>
        DecideAsync(approvalId, request, DurableCommandApprovalStatus.Denied, cancellationToken);

    private async Task<ActionResult<CommandApprovalDecisionResponse>> DecideAsync(
        Guid approvalId,
        CommandApprovalDecisionRequest? request,
        DurableCommandApprovalStatus decisionStatus,
        CancellationToken cancellationToken)
    {
        CommandApprovalOperatorCredentialResolution credential;
        try
        {
            credential = await credentials.ResolveAsync(HttpContext, cancellationToken);
        }
        catch (CommandApprovalOperatorCredentialRevocationUnavailableException)
        {
            return OperatorUnavailable();
        }

        if (!credential.IsAuthenticated || credential.ActorSha256 is null ||
            credential.AuthorizationSha256 is null || credential.Role is null ||
            credential.ProjectScopeSha256 is null)
        {
            return AuthenticationRequired();
        }

        var isAuthorized = decisionStatus switch
        {
            DurableCommandApprovalStatus.Granted => credential.CanGrant,
            DurableCommandApprovalStatus.Denied => credential.CanDeny,
            _ => false
        };
        if (!isAuthorized)
            return AuthorizationForbidden();

        try
        {
            if (request is null || approvalId == Guid.Empty || request.JobId == Guid.Empty ||
                request.RunId == Guid.Empty || request.RunAttemptId == Guid.Empty ||
                request.NodeExecutionId == Guid.Empty || request.OperationId == Guid.Empty ||
                request.ExpectedUpdatedAt == default ||
                !SqlServerCommandApprovalOperatorStore.IsCanonicalReasonCode(request.ReasonCode))
            {
                throw new CommandApprovalOperatorInvalidRequestException(
                    "The exact execution scope, state token, and canonical ReasonCode are required.");
            }

            var idempotencyKey = ReadRequiredSingleHeader("Idempotency-Key");
            var ticket = ReadOptionalSingleHeader(options.TicketHeaderName);
            var result = await store.DecideAsync(
                new CommandApprovalDecisionCommand(
                    approvalId,
                    request.JobId,
                    request.RunId,
                    request.RunAttemptId,
                    request.NodeExecutionId,
                    request.OperationId,
                    request.ExpectedUpdatedAt,
                    decisionStatus,
                    request.ReasonCode,
                    AgentCommandApprovalOperatorOptions.ProjectScopeSchemaVersion,
                    credential.ProjectScopeSha256,
                    AgentCommandApprovalOperatorOptions.AuthorizationContractVersion,
                    credential.Role.Value,
                    credential.ActorSha256,
                    credential.AuthorizationSha256,
                    idempotencyKey,
                    ticket),
                cancellationToken);
            return Ok(result);
        }
        catch (CommandApprovalOperatorInvalidRequestException exception)
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid command-approval decision",
                exception.Message));
        }
        catch (CommandApprovalOperatorNotFoundException)
        {
            return NotFound(CreateProblem(
                StatusCodes.Status404NotFound,
                "Command approval not found",
                "The exact command-approval execution scope was not found."));
        }
        catch (CommandApprovalOperatorConflictException exception)
        {
            return Conflict(CreateProblem(
                StatusCodes.Status409Conflict,
                "Command approval conflict",
                exception.Message));
        }
        catch (CommandApprovalOperatorUnavailableException)
        {
            return OperatorUnavailable();
        }
    }

    private string ReadRequiredSingleHeader(string headerName)
    {
        if (!Request.Headers.TryGetValue(headerName, out var values) ||
            values.Count != 1 || values[0] is not { } value ||
            !AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(value))
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                $"Exactly one canonical {headerName} header value is required.");
        }

        return value;
    }

    private string? ReadOptionalSingleHeader(string headerName)
    {
        if (!Request.Headers.TryGetValue(headerName, out var values))
            return null;
        if (values.Count != 1 || values[0] is not { } value ||
            !AgentCommandApprovalOperatorOptions.IsValidDecisionHeaderValue(value))
        {
            throw new CommandApprovalOperatorInvalidRequestException(
                $"{headerName} must be absent or contain exactly one canonical value.");
        }

        return value;
    }


    private UnauthorizedObjectResult AuthenticationRequired() => Unauthorized(CreateProblem(
        StatusCodes.Status401Unauthorized,
        "Command-approval operator authentication required",
        "A valid isolated operator credential is required."));

    private ObjectResult AuthorizationForbidden() => StatusCode(
        StatusCodes.Status403Forbidden,
        CreateProblem(
            StatusCodes.Status403Forbidden,
            "Command-approval operator authorization denied",
            "The authenticated operator credential is not permitted to perform this action."));

    private ObjectResult OperatorUnavailable()
    {
        Response.Headers.RetryAfter = "1";
        return StatusCode(
            StatusCodes.Status503ServiceUnavailable,
            CreateProblem(
                StatusCodes.Status503ServiceUnavailable,
                "Command-approval operator is unavailable",
                "The durable command-approval service could not complete the request."));
    }

    private ProblemDetails CreateProblem(int status, string title, string detail) => new()
    {
        Status = status,
        Title = title,
        Detail = detail,
        Extensions = { ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext) }
    };
}
