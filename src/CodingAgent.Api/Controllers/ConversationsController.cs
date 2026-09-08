using CodingAgent.Api.Configuration;
using CodingAgent.Api.Contracts;
using CodingAgent.Api.Conversations;
using CodingAgent.Api.Idempotency;
using CodingAgent.Api.Middleware;
using CodingAgent.Api.Security;
using CodingAgent.Application.Abstractions;
using CodingAgent.Domain.Models;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace CodingAgent.Api.Controllers;

/// <summary>跨任务、跨 Agent 会话共享消息通道。</summary>
[ApiController]
[Route("api/conversations")]
public sealed class ConversationsController(
    IConversationMemory conversations,
    AgentApiOptions? apiOptions = null,
    ApiKeyCredentialResolver? credentialResolver = null) : ControllerBase
{
    private static readonly JsonSerializerOptions FingerprintJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>按序读取共享会话消息，可使用 after 实现增量轮询。</summary>
    [HttpGet("{conversationId:guid}/messages")]
    [ProducesResponseType<IReadOnlyList<ConversationEntry>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IReadOnlyList<ConversationEntry>>> GetMessages(
        Guid conversationId,
        [FromQuery] long after = 0,
        [FromQuery] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.ConversationsRead))
            return ScopeForbidden(AgentApiScope.ConversationsRead);
        if (conversationId == Guid.Empty || after < 0 || limit is < 1 or > 500)
            return BadRequest(new ProblemDetails { Title = "会话查询参数无效", Status = StatusCodes.Status400BadRequest });
        try
        {
            return Ok(await conversations.GetAsync(
                principal.Owner,
                conversationId,
                after,
                limit,
                cancellationToken));
        }
        catch (ConversationPayloadAdmissionRejectedException)
        {
            return PayloadCapacityExceeded();
        }
        catch (ConversationPayloadAdmissionTimeoutException)
        {
            return PayloadAdmissionTimedOut();
        }
    }

    /// <summary>由用户、外部协调器或 Agent 向共享会话发送消息。</summary>
    [HttpPost("{conversationId:guid}/messages")]
    [ProducesResponseType<ConversationEntry>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ConversationEntry>> PostMessage(
        Guid conversationId,
        [FromBody] PostConversationMessageRequest request,
        CancellationToken cancellationToken)
    {
        var principal = GetPrincipal();
        if (!principal.HasAllScopes(AgentApiScope.ConversationsWrite))
            return ScopeForbidden(AgentApiScope.ConversationsWrite);
        if (conversationId == Guid.Empty)
            return BadRequest(new ProblemDetails { Title = "ConversationId 不能为空", Status = StatusCodes.Status400BadRequest });
        if (string.IsNullOrWhiteSpace(request.Role) || string.IsNullOrWhiteSpace(request.Content))
            return BadRequest(new ProblemDetails { Title = "Role 和 Content 不能为空", Status = StatusCodes.Status400BadRequest });

        var role = request.Role.Trim();
        var recipientRole = string.IsNullOrWhiteSpace(request.RecipientRole) ? null : request.RecipientRole.Trim();
        var content = request.Content.Trim();
        try
        {
            var idempotencyKey = PrincipalScopedIdempotency.ReadOptionalOrRequiredHeader(
                Request,
                apiOptions?.RequireIdempotencyKeyForMutations == true);
            ConversationMessageIdempotency? idempotency = null;
            if (idempotencyKey is not null)
            {
                var keyHash = PrincipalScopedIdempotency.CreateKeyHash(
                    idempotencyKey,
                    principal.Owner,
                    "agent-api-conversation-message-idempotency-key/v1");
                var requestBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new ConversationMessageFingerprint(
                        SchemaVersion: 1,
                        Action: "conversation.message.create",
                        ConversationId: conversationId,
                        RunId: request.RunId.GetValueOrDefault(),
                        Type: ConversationEntryType.AgentMessage,
                        Role: role,
                        RecipientRole: recipientRole,
                        Content: content),
                    FingerprintJsonOptions);
                idempotency = new ConversationMessageIdempotency(
                    keyHash,
                    PrincipalScopedIdempotency.Sha256Hex(requestBytes));
            }

            var result = await conversations.AddIdempotentAsync(principal.Owner, new ConversationEntry
            {
                ConversationId = conversationId,
                RunId = request.RunId.GetValueOrDefault(),
                Type = ConversationEntryType.AgentMessage,
                Role = role,
                RecipientRole = recipientRole,
                Content = content
            }, idempotency, cancellationToken);
            Response.Headers["Idempotency-Replayed"] = result.Replayed ? "true" : "false";
            return CreatedAtAction(
                nameof(GetMessages),
                new { conversationId, after = result.Entry.Sequence - 1 },
                result.Entry);
        }
        catch (ConversationPayloadAdmissionRejectedException)
        {
            return PayloadCapacityExceeded();
        }
        catch (ConversationPayloadAdmissionTimeoutException)
        {
            return PayloadAdmissionTimedOut();
        }
        catch (AgentApiInvalidIdempotencyKeyException exception)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的 Idempotency-Key",
                Detail = exception.Message,
                Status = StatusCodes.Status400BadRequest
            });
        }
        catch (ConversationIdempotencyConflictException exception)
        {
            return Conflict(new ProblemDetails
            {
                Title = "Idempotency-Key 已用于不同会话消息",
                Detail = exception.Message,
                Status = StatusCodes.Status409Conflict
            });
        }
    }

    private ObjectResult PayloadAdmissionTimedOut()
    {
        // Only queue expiration before SQL opens is translated here, not a generic timeout.
        Response.Headers.RetryAfter = "5";
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
        {
            Type = "urn:coding-agent:problem:conversation-payload-admission-timeout",
            Title = "Conversation payload admission wait expired",
            Detail = "The request expired while waiting for admission to the SQL conversation store. Retry later; " +
                     "reuse the same Idempotency-Key when retrying a write.",
            Status = StatusCodes.Status503ServiceUnavailable,
            Extensions =
            {
                ["code"] = "conversation_payload_admission_timeout",
                ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
            }
        });
    }

    private ObjectResult PayloadCapacityExceeded()
    {
        // This exception means admission failed before opening SQL, not an ambiguous write.
        // Retry-After is an advisory delay, not a guarantee of recovered capacity.
        Response.Headers.RetryAfter = "5";
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
        {
            Type = "urn:coding-agent:problem:conversation-payload-capacity-exceeded",
            Title = "Conversation payload capacity is temporarily unavailable",
            Detail = "The request was not admitted to the SQL conversation store. Retry later; " +
                     "reuse the same Idempotency-Key when retrying a write.",
            Status = StatusCodes.Status503ServiceUnavailable,
            Extensions =
            {
                ["code"] = "conversation_payload_capacity_exceeded",
                ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
            }
        });
    }

    private AgentApiPrincipal GetPrincipal() =>
        credentialResolver?.GetAuthenticatedPrincipal(HttpContext) ?? AgentApiPrincipal.LocalDevelopment;

    private ObjectResult ScopeForbidden(AgentApiScope requiredScope) =>
        StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
        {
            Type = "urn:coding-agent:problem:insufficient-scope",
            Title = "API credential has insufficient scope",
            Detail = "The authenticated API credential is not authorized for this operation.",
            Status = StatusCodes.Status403Forbidden,
            Extensions =
            {
                ["code"] = "insufficient_scope",
                ["requiredScopes"] = new[] { requiredScope.ToString() },
                ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
            }
        });

    private sealed record ConversationMessageFingerprint(
        int SchemaVersion,
        string Action,
        Guid ConversationId,
        Guid RunId,
        ConversationEntryType Type,
        string Role,
        string? RecipientRole,
        string Content);
}
