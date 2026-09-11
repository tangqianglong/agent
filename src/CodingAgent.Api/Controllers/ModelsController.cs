using System.Text.Json;
using CodingAgent.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace CodingAgent.Api.Controllers;

[ApiController]
[Route("api/models")]
public sealed class ModelsController(
    IOpenAIModelCatalog modelCatalog,
    ILogger<ModelsController> logger) : ControllerBase
{
    /// <summary>Returns models exposed by the configured OpenAI-compatible provider without exposing credentials.</summary>
    [HttpGet]
    [ProducesResponseType<OpenAIModelCatalog>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<OpenAIModelCatalog>> Get(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await modelCatalog.GetModelsAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   or InvalidOperationException
                                   or InvalidDataException
                                   or JsonException
                                   or TimeoutException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            try
            {
                logger.LogWarning(ex, "Unable to retrieve the configured provider model catalog.");
            }
            catch (Exception)
            {
                // Best-effort diagnostics must not replace this already-classified dependency response.
                // Never retry or report a logging failure through the same failing diagnostic path.
            }
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemDetails
            {
                Title = "模型列表暂时不可用",
                Detail = "无法从已配置的 OpenAI 兼容服务获取模型列表，请检查 Endpoint、API Key 和网络连接。",
                Status = StatusCodes.Status503ServiceUnavailable
            });
        }
    }
}

