using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace CodingAgent.Api.Middleware;

/// <summary>Ensures every MVC ProblemDetails response carries the canonical client-visible correlation ID.</summary>
public sealed class CorrelationIdProblemDetailsResultFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { Value: ProblemDetails problemDetails })
        {
            problemDetails.Extensions["correlationId"] =
                CorrelationIdMiddleware.GetCorrelationId(context.HttpContext);
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
