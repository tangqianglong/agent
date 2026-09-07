using CodingAgent.Api.Middleware;
using CodingAgent.Api.Configuration;
using CodingAgent.Api.Contracts;
using CodingAgent.Api.Security;
using CodingAgent.Application.Abstractions;
using CodingAgent.Application.Observability;
using CodingAgent.Domain.Models;
using CodingAgent.Api.Jobs;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Controllers;

[ApiController]
[Route("api/agent")]
public sealed class AgentController(
    IAgentOrchestrator orchestrator,
    AgentApiOptions apiOptions,
    SourceIdentityBindingVerifier sourceBindingVerifier,
    IAgentSubmissionAdmissionGate submissionAdmissionGate) : ControllerBase
{
    private readonly IAgentSubmissionAdmissionGate _submissionAdmissionGate =
        submissionAdmissionGate ?? throw new ArgumentNullException(nameof(submissionAdmissionGate));
    /// <summary>执行从需求规划到代码集成、构建和测试的完整自动开发工作流。</summary>
    [HttpPost("run")]
    [ProducesResponseType<AgentRunResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<AgentRunResult>> RunAsync([FromBody] RunAgentRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await _submissionAdmissionGate.EnsureCanSubmitAsync(cancellationToken);
        }
        catch (AgentJobSubmissionUnavailableException ex)
        {
            Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(ex.RetryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "Agent submissions are temporarily unavailable",
                Detail = "New submissions are not being accepted. Retry later.",
                Status = StatusCodes.Status503ServiceUnavailable
            });
        }

        if (!sourceBindingVerifier.TryValidate(
                Request, request.ProjectPath, request.SourceIdentity, out var bindingError))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "无效的源码身份绑定",
                Detail = bindingError,
                Status = StatusCodes.Status400BadRequest
            });
        }

        if (!apiOptions.EnableSynchronousRuns)
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Title = "同步 Agent 执行已禁用",
                Detail = "生产环境请使用持久化的 /api/jobs 后台任务接口。",
                Status = StatusCodes.Status403Forbidden
            });

        if (apiOptions.RequireHumanApproval)
            return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
            {
                Title = "当前策略要求人工审批",
                Detail = "请使用 /api/jobs 创建可持久化的审批任务。",
                Status = StatusCodes.Status403Forbidden
            });

        if (request.RequireHumanApproval)
            return BadRequest(new ProblemDetails
            {
                Title = "同步全自动运行不支持人工等待审批",
                Detail = "请将 requireHumanApproval 设为 false，并使用 /api/jobs 创建审批任务。",
                Status = StatusCodes.Status400BadRequest
            });

        try
        {
            return Ok(await orchestrator.RunAsync(request.ToDomain(), cancellationToken));
        }
        catch (AgentPromptMemoryAdmissionRejectedException exception)
        {
            Response.Headers.RetryAfter = exception.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            _ = AgentDiagnostics.TryRecordRunOverloadProjection("synchronous", exception.Failure);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Type = "urn:coding-agent:problem:execution-capacity-unavailable",
                Title = "Agent execution capacity is temporarily unavailable",
                Detail = AgentPromptMemoryAdmissionRejectedException.PublicProblemDetail,
                Status = StatusCodes.Status503ServiceUnavailable,
                Extensions =
                {
                    ["code"] = exception.FailureCode,
                    ["retryable"] = true,
                    ["correlationId"] = CorrelationIdMiddleware.GetCorrelationId(HttpContext)
                }
            });
        }
    }
}

